using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TcpSocket = System.Net.Sockets.TcpClient;

namespace SocketJack.Net {
    /// <summary>One RTMP v3 publishing session. The caller supplies FLV tag bodies.</summary>
    internal sealed class RtmpPublishConnection : IDisposable {
        const int HandshakeSize = 1536, ChunkSize = 4096, Extended = 0xffffff;
        readonly TcpSocket socket;
        readonly SemaphoreSlim writer = new SemaphoreSlim(1, 1);
        readonly byte[] output = new byte[ChunkSize + 16], header = new byte[11];
        readonly Dictionary<int, Channel> channels = new Dictionary<int, Channel>();
        Stream stream;
        int closed, inputChunkSize = 128;
        uint streamId, received, acknowledged, window;

        RtmpPublishConnection(IPAddress address) {
            socket = address == null ? new TcpSocket() : new TcpSocket(address.AddressFamily);
            socket.NoDelay = true;
        }

        internal static async Task<RtmpPublishConnection> ConnectAsync(Uri endpoint, CancellationToken cancellationToken) {
            if (endpoint == null) throw new ArgumentNullException(nameof(endpoint));
            if (!endpoint.IsAbsoluteUri || endpoint.Host.Length == 0 || endpoint.Port == 0 ||
                endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 ||
                endpoint.AbsolutePath.Length > 4096)
                throw new ArgumentException("Expected an RTMPS endpoint with /app/key.", nameof(endpoint));

            bool secure = endpoint.Scheme == "rtmps";
            IPAddress.TryParse(endpoint.IdnHost, out var address);
            if (!secure && !(endpoint.Scheme == "rtmp" && address != null && IPAddress.IsLoopback(address)))
                throw new ArgumentException("RTMPS is required outside literal loopback addresses.", nameof(endpoint));

            string[] parts = Array.ConvertAll(endpoint.AbsolutePath.Split('/'), Uri.UnescapeDataString);
            if (parts.Length != 3 || string.IsNullOrWhiteSpace(parts[1]) || string.IsNullOrWhiteSpace(parts[2]) ||
                Array.Exists(parts, p => p.Contains('/') || p.Contains('\\') || Array.Exists(p.ToCharArray(), char.IsControl)))
                throw new ArgumentException("Expected separate RTMP application and stream key components.", nameof(endpoint));

            cancellationToken.ThrowIfCancellationRequested();
            var connection = new RtmpPublishConnection(address);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            // Closing the socket interrupts connect, TLS and blocked I/O on .NET Standard as well.
            using var registration = deadline.Token.Register(connection.Dispose);
            try {
                int port = endpoint.Port < 0 ? (secure ? 443 : 1935) : endpoint.Port;
                if (address != null) await connection.socket.ConnectAsync(address, port).ConfigureAwait(false);
                else await connection.socket.ConnectAsync(endpoint.IdnHost, port).ConfigureAwait(false);
                connection.stream = connection.socket.GetStream();
                if (secure) {
                    var tls = new SslStream(connection.stream);
                    connection.stream = tls;
                    await tls.AuthenticateAsClientAsync(endpoint.IdnHost).ConfigureAwait(false);
                }
                await connection.StartAsync(parts[1], parts[2], endpoint.GetLeftPart(UriPartial.Authority),
                    deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                _ = connection.MonitorAsync();
                return connection;
            } catch {
                connection.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
                if (deadline.IsCancellationRequested) throw new TimeoutException("RTMP connection timed out.");
                throw;
            }
        }

        async Task StartAsync(string app, string key, string authority, CancellationToken ct) {
            byte[] hello = new byte[1 + HandshakeSize];
            hello[0] = 3;
            RandomNumberGenerator.Fill(hello.AsSpan(9));
            await stream.WriteAsync(hello, 0, hello.Length, ct).ConfigureAwait(false);
            byte[] reply = new byte[1 + HandshakeSize];
            await ReadAsync(reply, 0, reply.Length, ct).ConfigureAwait(false);
            if (reply[0] != 3) throw new InvalidDataException("Unsupported RTMP version.");
            // Send C2 as soon as S1 arrives. Some servers wait for it before S2.
            Array.Clear(reply, 5, 4);
            await stream.WriteAsync(reply, 1, HandshakeSize, ct).ConfigureAwait(false);
            await ReadAsync(reply, 1, HandshakeSize, ct).ConfigureAwait(false);
            if (!reply.AsSpan(9).SequenceEqual(hello.AsSpan(9)))
                throw new InvalidDataException("Invalid RTMP handshake.");

            await ControlAsync(1, ChunkSize, ct).ConfigureAwait(false);
            await CommandAsync("connect", 1, ct, new Dictionary<string, object> {
                ["app"] = app, ["tcUrl"] = authority + "/" + app, ["type"] = "nonprivate", ["objectEncoding"] = 0
            }).ConfigureAwait(false);
            await ReadRepliesAsync(1, ct).ConfigureAwait(false);
            await CommandAsync("createStream", 2, ct, (object)null).ConfigureAwait(false);
            await ReadRepliesAsync(2, ct).ConfigureAwait(false);
            await CommandAsync("publish", 0, ct, null, key, "live").ConfigureAwait(false);
            await ReadRepliesAsync(0, ct).ConfigureAwait(false);
        }

        Task CommandAsync(string name, int transaction, CancellationToken ct, params object[] arguments) {
            using var message = new MemoryStream();
            RtmpSession.Amf0WriteString(message, name);
            RtmpSession.Amf0WriteNumber(message, transaction);
            foreach (object arg in arguments) RtmpSession.Amf0WriteVal(message, arg);
            return WriteAsync(3, 20, streamId, 0, message.ToArray(), ct);
        }

        Task ControlAsync(byte type, uint value, CancellationToken ct) {
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            return WriteAsync(2, type, 0, 0, bytes, ct);
        }

        internal Task SendAsync(byte type, uint timestamp, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) {
            if (type != 8 && type != 9 && type != 18) throw new ArgumentOutOfRangeException(nameof(type));
            if (payload.IsEmpty || payload.Length > Extended) throw new ArgumentOutOfRangeException(nameof(payload));
            return WriteAsync(type == 8 ? 4 : type == 9 ? 6 : 5, type, streamId, timestamp, payload, cancellationToken);
        }

        async Task WriteAsync(int channel, byte type, uint id, uint time, ReadOnlyMemory<byte> data, CancellationToken ct) {
            ct.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            using var registration = deadline.Token.Register(Dispose);
            await writer.WaitAsync(deadline.Token).ConfigureAwait(false);
            try {
                if (Volatile.Read(ref closed) != 0) throw new IOException("RTMP session closed.");
                // Use a full type-0 header for each message so dropping stale frames before
                // transmission never changes how the receiver reconstructs timestamps.
                output[0] = (byte)channel;
                Put24(output, 1, (int)Math.Min(time, Extended));
                Put24(output, 4, data.Length);
                output[7] = type;
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(8), id);
                int offset = 12;
                while (!data.IsEmpty) {
                    if (time >= Extended) {
                        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(offset), time);
                        offset += 4;
                    }
                    int size = Math.Min(data.Length, ChunkSize);
                    data.Slice(0, size).CopyTo(output.AsMemory(offset));
                    await stream.WriteAsync(output, 0, offset + size, deadline.Token).ConfigureAwait(false);
                    data = data.Slice(size);
                    output[0] = (byte)(0xc0 | channel);
                    offset = 1;
                }
            } catch {
                // Resuming a partial RTMP message would corrupt all subsequent chunks.
                Dispose();
                ct.ThrowIfCancellationRequested();
                if (deadline.IsCancellationRequested) throw new TimeoutException("RTMP send timed out.");
                throw;
            } finally {
                writer.Release();
            }
        }

        static void Put24(byte[] data, int index, int value) {
            data[index] = (byte)(value >> 16);
            data[index + 1] = (byte)(value >> 8);
            data[index + 2] = (byte)value;
        }

        async Task MonitorAsync() {
            try {
                await ReadRepliesAsync(-1, CancellationToken.None).ConfigureAwait(false);
            } catch (Exception) {
                // The next send reports a closed session. Never expose server-supplied text or keys.
                Dispose();
            }
        }

        // During publishing the server can still request pings, acknowledgements or shutdown.
        async Task ReadRepliesAsync(int expected, CancellationToken ct) {
            while (true) {
                var message = await ReadChunkAsync(ct).ConfigureAwait(false);
                if (window != 0 && unchecked(received - acknowledged) >= window) {
                    acknowledged = received;
                    await ControlAsync(3, received, ct).ConfigureAwait(false);
                }
                if (message == null) continue;
                byte[] data = message.Data;
                switch (message.Type) {
                    case 1: // Set chunk size
                        uint size = ControlValue(data, 4);
                        if (size == 0 || size > int.MaxValue) throw new InvalidDataException();
                        inputChunkSize = (int)size;
                        break;
                    case 2: // Abort
                        if (channels.TryGetValue((int)ControlValue(data, 4), out var aborted)) aborted.Offset = 0;
                        break;
                    case 4: // Ping request
                        if (data.Length == 6 && data[0] == 0 && data[1] == 6) {
                            data[1] = 7;
                            await WriteAsync(2, 4, 0, 0, data, ct).ConfigureAwait(false);
                        }
                        break;
                    case 5: window = ControlValue(data, 4); break;
                    case 6: await ControlAsync(5, ControlValue(data, 5), ct).ConfigureAwait(false); break;
                    case 17: // AMF0 command carried in a flex message
                    case 20:
                        if (HandleReply(message, expected)) return;
                        break;
                }
            }
        }

        static uint ControlValue(byte[] data, int length) {
            if (data.Length != length) throw new InvalidDataException();
            return BinaryPrimitives.ReadUInt32BigEndian(data);
        }

        async Task ReadAsync(byte[] buffer, int index, int count, CancellationToken ct) {
            while (count > 0) {
                int n = await stream.ReadAsync(buffer, index, count, ct).ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException("RTMP peer disconnected.");
                index += n;
                count -= n;
                received = unchecked(received + (uint)n);
            }
        }

        sealed class Channel {
            internal byte Type;
            internal uint StreamId;
            internal bool ExtendedTime;
            internal int Offset;
            internal byte[] Data;
        }

        // Only control and status messages are expected from a publishing server.
        // Bound assembly to 16 independent chunk streams of at most 64 KiB each.
        async Task<Channel> ReadChunkAsync(CancellationToken ct) {
            await ReadAsync(header, 0, 1, ct).ConfigureAwait(false);
            int format = header[0] >> 6, id = header[0] & 63;
            if (id < 2) {
                await ReadAsync(header, 0, id + 1, ct).ConfigureAwait(false);
                id = 64 + header[0] + (id == 1 ? 256 * header[1] : 0);
            }
            if (!channels.TryGetValue(id, out var channel)) {
                if (format != 0 || channels.Count >= 16) throw new InvalidDataException();
                channels.Add(id, channel = new Channel());
            }
            if (format != 3) {
                if (channel.Offset != 0) throw new InvalidDataException();
                await ReadAsync(header, 0, format == 0 ? 11 : format == 1 ? 7 : 3, ct).ConfigureAwait(false);
                channel.ExtendedTime = header[0] == 255 && header[1] == 255 && header[2] == 255;
                if (format == 0) channel.StreamId = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(7));
                if (format <= 1) {
                    int length = (header[3] << 16) | (header[4] << 8) | header[5];
                    if (length > 65536) throw new InvalidDataException("RTMP reply exceeds size limit.");
                    channel.Type = header[6];
                    if (channel.Data?.Length != length) channel.Data = new byte[length];
                }
            }
            if (channel.ExtendedTime) await ReadAsync(header, 0, 4, ct).ConfigureAwait(false);
            int take = Math.Min(inputChunkSize, channel.Data.Length - channel.Offset);
            await ReadAsync(channel.Data, channel.Offset, take, ct).ConfigureAwait(false);
            channel.Offset += take;
            if (channel.Offset < channel.Data.Length) return null;
            channel.Offset = 0;
            return channel;
        }

        bool HandleReply(Channel message, int expected) {
            var reader = new ReplyReader(message.Data);
            if (message.Type == 17 && reader.Take(1)[0] != 0) throw new InvalidDataException();
            string name = reader.Value() as string;
            if (name == "_error" || name == "close") throw new InvalidDataException("RTMP request rejected.");
            if (name != "_result" && name != "onStatus") return false;
            if (!(reader.Value() is double transaction)) throw new InvalidDataException();
            if (name == "_result" && transaction != expected) return false;
            reader.Value(); // command object
            object info = reader.Value();
            if (name == "_result" && expected == 2) {
                if (!(info is double id) || !(id >= 1 && id <= int.MaxValue && id == Math.Truncate(id)))
                    throw new InvalidDataException("Invalid RTMP stream identifier.");
                streamId = (uint)id;
                return true;
            }
            if (info is Dictionary<string, object> fields && fields.TryGetValue("code", out var code)) {
                if (expected == 1 && name == "_result" && code as string == "NetConnection.Connect.Success") return true;
                if (expected == 0 && name == "onStatus" && message.StreamId == streamId &&
                    code as string == "NetStream.Publish.Start") return true;
            }
            throw new InvalidDataException("RTMP server did not accept or ended publishing.");
        }

        // Restrict AMF0 to the values needed for server replies. Never allocate based
        // on an advertised array count, or include server-provided text in exceptions.
        ref struct ReplyReader {
            ReadOnlySpan<byte> rest;
            internal ReplyReader(byte[] data) { rest = data; }
            internal ReadOnlySpan<byte> Take(int length) {
                if ((uint)length > (uint)rest.Length) throw new InvalidDataException("Truncated RTMP reply.");
                var result = rest.Slice(0, length);
                rest = rest.Slice(length);
                return result;
            }
            string Text() => Encoding.UTF8.GetString(Take(BinaryPrimitives.ReadUInt16BigEndian(Take(2))));

            internal object Value(int depth = 0) {
                if (depth > 8) throw new InvalidDataException("RTMP reply nesting limit exceeded.");
                byte marker = Take(1)[0];
                switch (marker) {
                    case 0: return BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(Take(8)));
                    case 1: return Take(1)[0] != 0;
                    case 2: return Text();
                    case 5: case 6: return null;
                    case 3: case 8:
                        if (marker == 8) Take(4);
                        var values = new Dictionary<string, object>();
                        while (true) {
                            string key = Text();
                            if (key.Length == 0 && !rest.IsEmpty && rest[0] == 9) {
                                Take(1);
                                return values;
                            }
                            if (values.Count >= 128) throw new InvalidDataException("Too many RTMP reply fields.");
                            if (!values.TryAdd(key, Value(depth + 1)))
                                throw new InvalidDataException("Duplicate RTMP reply field.");
                        }
                    case 10:
                        uint count = BinaryPrimitives.ReadUInt32BigEndian(Take(4));
                        if (count > 128) throw new InvalidDataException("Too many RTMP reply values.");
                        for (int i = 0; i < count; i++) Value(depth + 1);
                        return null;
                    case 11: Take(10); return null;
                    case 12: return Encoding.UTF8.GetString(Take(BinaryPrimitives.ReadInt32BigEndian(Take(4))));
                    default: throw new InvalidDataException("Unsupported RTMP reply value.");
                }
            }
        }

        public void Dispose() {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            socket.Dispose();
            stream?.Dispose();
        }
    }
}
