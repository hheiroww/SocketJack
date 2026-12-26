using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SocketJack.Net
{
    /// <summary>
    /// Publishes live AVC and AAC or Opus over one RTMP connection. The encoder stays local.
    /// Independent track pumps can share a publisher. There is no segment or replay queue.
    /// </summary>
    public sealed class NarrowBandAudioVideoTransport : IDisposable
    {
        private readonly RtmpPublishConnection connection;
        private readonly SemaphoreSlim writer = new SemaphoreSlim(1, 1);
        private uint videoTime;
        private bool hasPicture;
        private bool opusStarted;
        private static readonly byte[] OpusHeader = {
            0x90, (byte)'O', (byte)'p', (byte)'u', (byte)'s',
            (byte)'O', (byte)'p', (byte)'u', (byte)'s', (byte)'H', (byte)'e', (byte)'a', (byte)'d',
            1, 2, 0, 0, 0x80, 0xbb, 0, 0, 0, 0, 0
        };

        private NarrowBandAudioVideoTransport(RtmpPublishConnection connection) => this.connection = connection;

        /// <summary>Publish to rtmps://host/app/key. Cleartext RTMP is limited to loopback tests.</summary>
        public static async Task<NarrowBandAudioVideoTransport> ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
        {
            var connection = await RtmpPublishConnection.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            return new NarrowBandAudioVideoTransport(connection);
        }

        /// <summary>
        /// One producer and one encoder can share a fixed-size, latest-only frame.
        /// An unchanged picture needs no encoder work until a refresh is requested.
        /// </summary>
        public sealed class VideoFrameBuffer
        {
            private readonly byte[] pixels;
            private bool initialized, dirty;

            /// <summary>Allocate storage for one uncompressed picture.</summary>
            public VideoFrameBuffer(int byteCount)
            {
                if (byteCount <= 0) throw new ArgumentOutOfRangeException(nameof(byteCount));
                pixels = new byte[byteCount];
            }

            /// <summary>Copy only a new picture. The caller can immediately reuse its memory.</summary>
            public bool Update(ReadOnlySpan<byte> frame)
            {
                if (frame.Length != pixels.Length) throw new ArgumentException("Frame size changed.", nameof(frame));
                lock (pixels)
                {
                    if (initialized && frame.SequenceEqual(pixels)) return false;
                    frame.CopyTo(pixels);
                    initialized = dirty = true;
                    return true;
                }
            }

            /// <summary>Consume the newest pending picture, or refresh the last one for a decoder heartbeat.</summary>
            public bool TryCopyTo(Span<byte> destination, bool refresh = false)
            {
                lock (pixels)
                {
                    if (!initialized || (!dirty && !refresh)) return false;
                    pixels.AsSpan().CopyTo(destination);
                    dirty = false;
                    return true;
                }
            }
        }

        /// <summary>
        /// Forward a local encoder's FLV output as RTMP messages, ignoring encoder metadata.
        /// Supply one multiplexed stream or independent single-track streams. For sparse
        /// CFR encoder input, videoTimeMs maps each AVC picture to its capture time in ms
        /// on the audio clock. Sequence headers do not consume a timestamp.
        /// </summary>
        public async Task PublishFlvAsync(Stream source, Func<uint, uint> videoTimeMs = null, CancellationToken cancellationToken = default)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            byte[] header = new byte[13];
            await ReadAsync(source, header, cancellationToken).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32BigEndian(header) != 0x464C5601 || (header[4] & ~5) != 0 || header[4] == 0 ||
                BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5)) != 9 || BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(9)) != 0)
                throw new InvalidDataException("Expected an FLV version 1 encoder stream.");
            int tracks = header[4];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int first = await source.ReadAsync(header.AsMemory(0, 11), cancellationToken).ConfigureAwait(false);
                if (first == 0) return;
                await ReadAsync(source, header.AsMemory(first, 11 - first), cancellationToken).ConfigureAwait(false);
                int length = (int)(BinaryPrimitives.ReadUInt32BigEndian(header) & 0xffffff);
                uint time = (BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(3)) & 0xffffff) | ((uint)header[7] << 24);
                byte type = header[0];
                if (length < 1 || length > 2097152 - 5 || header[8] != 0 || header[9] != 0 || header[10] != 0 ||
                    (type != 8 && type != 9 && type != 18) || (type == 8 && (tracks & 4) == 0) || (type == 9 && (tracks & 1) == 0))
                    throw new InvalidDataException("Invalid FLV tag header.");
                byte[] buffer = ArrayPool<byte>.Shared.Rent(length + 4);
                try
                {
                    await ReadAsync(source, buffer.AsMemory(0, length + 4), cancellationToken).ConfigureAwait(false);
                    if (BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(length)) != length + 11)
                        throw new InvalidDataException("Invalid FLV tag length.");
                    if (type == 18) continue;
                    if (type == 8 && (length < 3 || (buffer[0] >> 4) != 10 || buffer[1] > 1))
                        throw new InvalidDataException("Expected AAC.");
                    if (type == 9 && (length < 5 || (buffer[0] & 15) != 7 || buffer[1] > 2 ||
                        buffer[2] != 0 || buffer[3] != 0 || buffer[4] != 0))
                        throw new InvalidDataException("Expected AVC without frame reordering.");
                    bool picture = type == 9 && buffer[1] == 1;
                    if (picture && videoTimeMs != null) time = videoTimeMs(time);
                    await writer.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        await connection.SendAsync(type, time, buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                        if (picture) { videoTime = time; hasPicture = true; }
                    }
                    finally { writer.Release(); }
                }
                finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
            }
        }

        /// <summary>
        /// Send one stereo 48 kHz Opus packet using Enhanced RTMP audio. Use
        /// only when the receiver supports Opus, in place of the AAC track.
        /// </summary>
        public async Task SendOpusAsync(uint timestampMs, ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
        {
            if (packet.IsEmpty || packet.Length > 1275) throw new ArgumentOutOfRangeException(nameof(packet));
            await writer.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!opusStarted)
                {
                    await connection.SendAsync(8, timestampMs, OpusHeader, cancellationToken).ConfigureAwait(false);
                    opusStarted = true;
                }
                byte[] message = new byte[5 + packet.Length];
                OpusHeader.AsSpan(0, 5).CopyTo(message);
                message[0] = 0x91;
                packet.Span.CopyTo(message.AsSpan(5));
                await connection.SendAsync(8, timestampMs, message, cancellationToken).ConfigureAwait(false);
            }
            finally { writer.Release(); }
        }

        /// <summary>
        /// Send a bounded batch of changes as one optional AMF0 data event on the same
        /// stream. Each update is prefixed by its 16-bit big-endian byte count.
        /// Returns false before the first video picture. Await each send before dequeuing more.
        /// </summary>
        public async Task<bool> SendChangesAsync(ReadOnlyMemory<byte> batch, CancellationToken cancellationToken = default)
        {
            if (batch.IsEmpty || batch.Length > 16384) throw new ArgumentOutOfRangeException(nameof(batch));
            for (int offset = 0; offset < batch.Length;)
            {
                if (batch.Length - offset < 2) throw new InvalidDataException("Missing update length.");
                int length = BinaryPrimitives.ReadUInt16BigEndian(batch.Span.Slice(offset));
                if (length == 0 || length > 8192 || length > batch.Length - offset - 2)
                    throw new InvalidDataException("Invalid update length.");
                offset += 2 + length;
            }
            const string name = "onSurfaceChange";
            int size = (batch.Length + 2) / 3 * 4;
            byte[] data = new byte[6 + name.Length + size];
            data[0] = 2;
            data[2] = (byte)name.Length;
            Encoding.ASCII.GetBytes(name, 0, name.Length, data, 3);
            data[3 + name.Length] = 2;
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(4 + name.Length), (ushort)size);
            System.Buffers.Text.Base64.EncodeToUtf8(batch.Span, data.AsSpan(6 + name.Length), out _, out _);
            await writer.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!hasPicture) return false;
                await connection.SendAsync(18, unchecked(videoTime + 1), data, cancellationToken).ConfigureAwait(false);
                return true;
            }
            finally { writer.Release(); }
        }

        private static async Task ReadAsync(Stream source, Memory<byte> target, CancellationToken ct)
        {
            while (!target.IsEmpty)
            {
                int read = await source.ReadAsync(target, ct).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("Incomplete encoder output.");
                target = target.Slice(read);
            }
        }

        /// <summary>Close this publisher. The caller owns the local encoder streams.</summary>
        public void Dispose() => connection.Dispose();
    }
}
