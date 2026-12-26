using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SocketJack.Net;
using Transport = SocketJack.Net.NarrowBandAudioVideoTransport;

namespace SocketJack.Tests;

[TestClass]
public sealed class NarrowBandAudioVideoTransportTests {
    [TestMethod]
    public void LatestPictureCoalescesChangesAndOnlyRefreshesOnDemand() {
        var buffer = new Transport.VideoFrameBuffer(4);
        var picture = new byte[4];
        Assert.IsFalse(buffer.TryCopyTo(picture, refresh: true));
        Assert.IsTrue(buffer.Update(picture), "Even a black first frame must be sent.");
        Assert.IsFalse(buffer.Update(picture));
        Assert.IsTrue(buffer.TryCopyTo(picture));
        Assert.IsFalse(buffer.TryCopyTo(picture));

        picture[0] = 1;
        Assert.IsTrue(buffer.Update(picture));
        picture[3] = 2;
        Assert.IsTrue(buffer.Update(picture));
        Array.Clear(picture);
        Assert.IsTrue(buffer.TryCopyTo(picture));
        CollectionAssert.AreEqual(new byte[] { 1, 0, 0, 2 }, picture);
        Assert.IsFalse(buffer.Update(picture));
        Assert.IsFalse(buffer.TryCopyTo(picture));
        Array.Clear(picture);
        Assert.IsTrue(buffer.TryCopyTo(picture, refresh: true));
        CollectionAssert.AreEqual(new byte[] { 1, 0, 0, 2 }, picture);
        Assert.ThrowsException<ArgumentException>(() => buffer.Update(new byte[3]));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => new Transport.VideoFrameBuffer(0));
    }

    [DataTestMethod]
    [DataRow("rtmp://192.0.2.1/live/sample")]
    [DataRow("rtmp://localhost/live/sample")]
    [DataRow("https://127.0.0.1/live/sample")]
    [DataRow("rtmps://example.invalid/live/")]
    [DataRow("rtmps://example.invalid/live/path%2Fsample")]
    [DataRow("rtmps://example.invalid/live/sample?param=1")]
    public async Task RejectsInvalidEndpointsBeforeConnecting(string address) {
        await Assert.ThrowsExceptionAsync<ArgumentException>(() =>
            Transport.ConnectAsync(new Uri(address), new CancellationToken(canceled: true)));
    }

    [TestMethod]
    public async Task CancellationInterruptsAnUnansweredHandshake() {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource();
        var connecting = Transport.ConnectAsync(new Uri($"rtmp://{listener.LocalEndpoint}/live/sample"), stop.Token);
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        var hello = new byte[1537];
        await peer.GetStream().ReadExactlyAsync(hello, deadline.Token);
        Assert.AreEqual(3, (int)hello[0]);
        stop.Cancel();
        var canceled = await Assert.ThrowsExceptionAsync<OperationCanceledException>(() =>
            connecting.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.AreEqual(stop.Token, canceled.CancellationToken);
    }

    [TestMethod]
    public Task PublishesAudioVideoAndBatchedChangesOnOneStream() =>
        WithPublisher(async (publisher, upload, ct) => {
            byte[] changes = { 0, 2, 10, 11, 0, 1, 12 };
            byte[] avcHeader = { 0x17, 0, 0, 0, 0, 1 };
            byte[] aacHeader = { 0xaf, 0, 0x11, 0x90 };
            using var headers = new FragmentedStream(Flv((18, 0, new byte[] { 5 }),
                (9, 0, avcHeader), (8, 0, aacHeader)));
            await publisher.PublishFlvAsync(headers, _ => throw new AssertFailedException("Unexpected picture."), ct);
            Assert.IsFalse(await publisher.SendChangesAsync(changes, ct));
            await ExpectMessage(upload, 9, 0, avcHeader, ct);
            await ExpectMessage(upload, 8, 0, aacHeader, ct);

            // Three RTMP chunks, including two continuations with extended timestamps.
            const uint captureTime = 0x01020304;
            var picture = new byte[8192 + 37];
            picture[0] = 0x17;
            picture[1] = 1;
            for (int i = 5; i < picture.Length; i++) picture[i] = (byte)(i % 251);
            byte[] audio = { 0xaf, 1, 0, 1, 2 };
            using var frames = new FragmentedStream(Flv((9, 33, picture), (8, captureTime + 1, audio)));
            var mapped = new List<uint>();
            await publisher.PublishFlvAsync(frames, time => { mapped.Add(time); return captureTime; }, ct);
            CollectionAssert.AreEqual(new uint[] { 33 }, mapped);
            Assert.IsTrue(await publisher.SendChangesAsync(changes, ct));
            await ExpectMessage(upload, 9, captureTime, picture, ct);
            await ExpectMessage(upload, 8, captureTime + 1, audio, ct);
            // AMF0 string pair. The second string contains both length-prefixed changes.
            byte[] data = Encoding.ASCII.GetBytes("\u0002\0\u000fonSurfaceChange\u0002\0\u000cAAIKCwABDA==");
            await ExpectMessage(upload, 18, captureTime + 1, data, ct);
        });

    [TestMethod]
    public Task SendsOneOpusSequenceHeaderThenIndividualLivePackets() =>
        WithPublisher(async (publisher, upload, ct) => {
            byte[] opus = { 0xfc, 0xff, 0xfe };
            await publisher.SendOpusAsync(0, opus, ct);
            await publisher.SendOpusAsync(20, opus, ct);
            await ExpectMessage(upload, 8, 0, [0x90, .. "OpusOpusHead"u8.ToArray(), 1, 2, 0, 0, 128, 187, 0, 0, 0, 0, 0], ct);
            foreach (uint time in new uint[] { 0, 20 })
                await ExpectMessage(upload, 8, time, [0x91, 79, 112, 117, 115, .. opus], ct);
            await Assert.ThrowsExceptionAsync<ArgumentOutOfRangeException>(() => publisher.SendOpusAsync(40, new byte[1276], ct));
        });

    [TestMethod]
    public Task RejectsMalformedTagsAndChangesBeforeSendingThem() =>
        WithPublisher(async (publisher, upload, ct) => {
            byte[] audio = { 0xaf, 1, 42 };
            byte[] valid = Flv((8, 0, audio));
            foreach (int index in new[] { 0, 4, 8, 12, 13, 21, valid.Length - 1 }) {
                var bad = (byte[])valid.Clone();
                bad[index] ^= 0x80;
                await Reject(bad);
            }
            var videoOnly = (byte[])valid.Clone();
            videoOnly[4] = 1;
            await Reject(videoOnly);
            await Reject(Flv((8, 0, new byte[] { 0x2f, 1, 42 })));
            await Reject(Flv((9, 0, new byte[] { 0x17, 1, 0, 0, 1, 42 })));
            using var truncated = new MemoryStream(valid[..^1]);
            await Assert.ThrowsExceptionAsync<EndOfStreamException>(() => publisher.PublishFlvAsync(truncated, cancellationToken: ct));

            foreach (var batch in new byte[][] { [0], [0, 0], [0, 2, 1], [0, 1, 42, 0] })
                await Assert.ThrowsExceptionAsync<InvalidDataException>(() => publisher.SendChangesAsync(batch, ct));
            await Assert.ThrowsExceptionAsync<ArgumentOutOfRangeException>(() => publisher.SendChangesAsync(new byte[16385], ct));

            // A valid tag must still be the first message the receiver sees.
            using var good = new MemoryStream(valid);
            await publisher.PublishFlvAsync(good, cancellationToken: ct);
            await ExpectMessage(upload, 8, 0, audio, ct);

            async Task Reject(byte[] bytes) {
                using var stream = new MemoryStream(bytes);
                await Assert.ThrowsExceptionAsync<InvalidDataException>(() => publisher.PublishFlvAsync(stream, cancellationToken: ct));
            }
        });

    private static async Task WithPublisher(Func<Transport, UploadStream, CancellationToken, Task> test) {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var server = new HttpServer(new NetworkOptions { BindAddress = IPAddress.Loopback, Logging = false, UsePeerToPeer = false }, 0);
        var opened = new TaskCompletionSource<(string, string, UploadStream)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.MapRtmpPublish("live", (_, app, key, upload, _) => {
            opened.TrySetResult((app, key, upload));
            return finished.Task;
        });
        Assert.IsTrue(server.Listen());
        try {
            using var publisher = await Transport.ConnectAsync(new Uri($"rtmp://{server.Socket.LocalEndPoint}/live/sample"), ct);
            var (app, key, upload) = await opened.Task.WaitAsync(ct);
            Assert.AreEqual("live", app);
            Assert.AreEqual("sample", key);
            await test(publisher, upload, ct);
        } finally {
            finished.TrySetResult();
        }
    }

    private static async Task ExpectMessage(UploadStream upload, byte type, uint time, byte[] body, CancellationToken ct) {
        var packet = await upload.ReadAsync(ct);
        Assert.IsNotNull(packet);
        Assert.AreEqual(body.Length + 5, packet.Length);
        Assert.AreEqual(type, packet[0]);
        Assert.AreEqual(time, BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(1)));
        CollectionAssert.AreEqual(body, packet[5..]);
    }

    private sealed class FragmentedStream(byte[] bytes) : MemoryStream(bytes) {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 7)], cancellationToken);
    }

    private static byte[] Flv(params (byte Type, uint Time, byte[] Data)[] tags) {
        using var stream = new MemoryStream();
        stream.Write(new byte[] { 0x46, 0x4c, 0x56, 1, 5, 0, 0, 0, 9, 0, 0, 0, 0 });
        foreach (var (type, time, data) in tags) {
            int size = data.Length;
            stream.Write(new byte[] { type, (byte)(size >> 16), (byte)(size >> 8), (byte)size,
                (byte)(time >> 16), (byte)(time >> 8), (byte)time, (byte)(time >> 24), 0, 0, 0 });
            stream.Write(data);
            stream.Write(new byte[] { 0, 0, (byte)((size + 11) >> 8), (byte)(size + 11) });
        }
        return stream.ToArray();
    }
}
