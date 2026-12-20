using System.IO.Pipes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SocketJack.Hosting;

namespace SocketJack.Tests;

[TestClass]
public sealed class WebsiteHostTests
{
    private class App : IWebsiteModule
    {
        internal bool Healthy = true;
        internal int Disposals;
        public virtual Task<bool> ReadyAsync(CancellationToken token) => Task.FromResult(Healthy);
        public virtual Task DispatchAsync(ModuleExchange exchange, CancellationToken token)
            => exchange.Input.CopyToAsync(exchange.Output, 8192, token);
        public void Dispose() => Interlocked.Increment(ref Disposals);
        internal Task<IWebsiteModule> Start(CancellationToken _) => Task.FromResult<IWebsiteModule>(this);
    }

    [TestMethod]
    public void LauncherRefusesServiceAccountsAndHostIdentity()
    {
        foreach (string rejected in new[] { "", "S-1-5-18", "S-1-5-19", "S-1-5-20", "S-1-5-32-544", "S-1-5-21-1-2-3-500" })
            Assert.ThrowsException<ArgumentException>(() => new WindowsModuleLauncher(rejected, () => null, _ => null));
        if (!OperatingSystem.IsWindows()) return;
        using var current = System.Security.Principal.WindowsIdentity.GetCurrent();
        string sid = current.User.Value;
        if (!sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || uint.Parse(sid.Split('-').Last()) < 1000) return;
        var spec = new ModuleProcessSpec(Environment.ProcessPath, Environment.CurrentDirectory, "--version");
        var token = current.AccessToken;
        var launcher = new WindowsModuleLauncher(sid, () => token, _ => spec);
        Assert.ThrowsException<UnauthorizedAccessException>(() => launcher.Start(spec));
        Assert.ThrowsException<ArgumentException>(() => launcher.Start(new ModuleProcessSpec("relative.exe", Environment.CurrentDirectory)));
    }

    [TestMethod]
    public void DomainPortAndWholePathSegmentsDecideRoute()
    {
        using var host = new WebsiteHost();
        var root = host.Register("home", "example.test", 8080);
        var child = host.Register("docs", "example.test", 8080, "/docs/");
        var other = host.Register("other", "bücher.test", 8080, "/docs");
        var tls = host.Register("another-port", "example.test", 8443);
        Assert.AreSame(root, host.Resolve("EXAMPLE.test.", 8080, "/docs2"));
        Assert.AreSame(child, host.Resolve("example.test", 8080, "/docs"));
        child.Enabled = false;
        Assert.AreSame(child, host.Resolve("example.test", 8080, "/DOCS/item"));
        Assert.AreSame(other, host.Resolve("xn--bcher-kva.test", 8080, "/docs"));
        Assert.AreSame(tls, host.Resolve("example.test", 8443, "/docs"));
        Assert.IsNull(host.Resolve("foo.example.test", 8080, "/docs"));
        Assert.ThrowsException<InvalidOperationException>(() => host.Register("copy", "example.test", 8080, "/Docs"));
        Assert.ThrowsException<InvalidOperationException>(() => host.Register("DOCS", "other.test", 8080));
        foreach (string path in new[] { "//docs", "/x/../docs", "/%2fdocs", "/docs?x=y", "/docs\\test" })
            Assert.ThrowsException<ArgumentException>(() => host.Resolve("example.test", 8080, path));
    }

    [TestMethod]
    public async Task ReleaseSwitchDoesNotStealSessionsAndDrainsOnLastLease()
    {
        using var host = new WebsiteHost();
        var site = host.Register("root", "example.test", 8080, maxGenerations: 2);
        var one = new App();
        var two = new App();
        await site.ActivateAsync("one", one.Start, null);
        var request = site.Acquire();
        using (var first = site.Acquire("room")) Assert.AreSame(one, first.Module);
        await site.ActivateAsync("two", two.Start, "one");
        using (var latest = site.Acquire()) Assert.AreSame(two, latest.Module);
        using (var sticky = site.Acquire("room")) Assert.AreSame(one, sticky.Module);
        Assert.AreEqual("one", site.PreviousRelease);
        int launches = 0;
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => site.ActivateAsync("three", ct =>
        {
            launches++;
            return new App().Start(ct);
        }, "two"));
        Assert.AreEqual(0, launches);
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => site.ActivateAsync("one", one.Start, "two"));
        site.EndSession("room");
        Assert.AreEqual(0, one.Disposals);
        request.Dispose();
        request.Dispose();
        Assert.AreEqual(1, one.Disposals);
        Assert.AreEqual(1, site.LiveGenerations);
        Assert.ThrowsException<ObjectDisposedException>(() => _ = request.Module);
        using (var pinned = site.Acquire("room"))
        {
            Assert.AreSame(two, pinned.Module);
            host.Dispose();
            Assert.AreEqual(0, two.Disposals);
            Assert.ThrowsException<ObjectDisposedException>(() => site.Acquire());
        }
        Assert.AreEqual(1, two.Disposals);
    }

    [TestMethod]
    public async Task FailedStaleAndRevokedBuildsLeaveOldVersionServing()
    {
        using var host = new WebsiteHost();
        var site = host.Register("root", "example.test", 8080);
        var first = new App();
        var failed = new App { Healthy = false };
        var revoked = new App();
        await site.ActivateAsync("one", first.Start, null);
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => site.ActivateAsync("two", failed.Start, "one"));
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => site.ActivateAsync("two", revoked.Start, "one", stillApproved: () => false));
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => site.ActivateAsync("stale", first.Start, null));
        Assert.AreEqual(1, failed.Disposals);
        Assert.AreEqual(1, revoked.Disposals);
        Assert.IsNull(site.PreviousRelease);
        using var lease = site.Acquire();
        Assert.AreSame(first, lease.Module);
        Assert.AreEqual(0, first.Disposals);
    }

    [TestMethod]
    public async Task RollbackRestoresLiveGenerationOrRecreatesDrainedVersion()
    {
        using var host = new WebsiteHost();
        var site = host.Register("root", "example.test", 8080);
        int starts = 0;
        Task<IWebsiteModule> Start(CancellationToken ct) { starts++; return new App().Start(ct); }
        await site.ActivateAsync("one", Start, null);
        using var session = site.Acquire();
        await site.ActivateAsync("two", Start, "one");
        await site.RollbackAsync("two");
        using (var lease = site.Acquire()) Assert.AreSame(session.Module, lease.Module);
        Assert.AreEqual(2, starts);
        await site.RollbackAsync("one");
        Assert.AreEqual(3, starts);
        Assert.AreEqual("two", site.ActiveRelease);
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => site.RollbackAsync("stale"));
    }

    [TestMethod]
    public async Task CandidatePreparationDoesNotStopTrafficAndCancelledLaunchRetiresLateWorker()
    {
        using var host = new WebsiteHost();
        var site = host.Register("root", "example.test", 8080);
        var late = new App();
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<IWebsiteModule>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await site.ActivateAsync("one", new App().Start, null);
        var attempt = site.ActivateAsync("two", _ => { start.SetResult(true); return finish.Task; }, "one", cts.Token);
        await start.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using (var lease = site.Acquire()) Assert.AreEqual("one", lease.ReleaseId);
        cts.Cancel();
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => attempt);
        finish.SetResult(late);
        Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref late.Disposals) == 1, 3000));
        Assert.AreEqual("one", site.ActiveRelease);
    }

    private sealed class DuplexApp : App
    {
        internal readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task DispatchAsync(ModuleExchange exchange, CancellationToken token)
        {
            if (exchange.Metadata[0] == 99) throw new InvalidOperationException("private-worker-error");
            if (exchange.Metadata[0] == 0)
            {
                Started.TrySetResult(true);
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Released.TrySetResult(true); }
            }
            await exchange.Output.WriteAsync(exchange.Metadata, token);
            await base.DispatchAsync(exchange, token);
        }
    }

    // Exercising both ends with async pipes avoids process-global stdout manipulation in the test runner.
    private sealed class LocalLauncher : IModuleWorkerLauncher, IModuleWorkerProcess
    {
        private readonly NamedPipeServerStream server;
        private readonly NamedPipeClientStream client;
        internal readonly Task Completion;
        public Stream ToWorker => client;
        public Stream FromWorker => client;
        internal LocalLauncher(IWebsiteModule app)
        {
            string id = Guid.NewGuid().ToString("N");
            server = new NamedPipeServerStream(id, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var ready = server.WaitForConnectionAsync();
            client = new NamedPipeClientStream(".", id, PipeDirection.InOut, PipeOptions.Asynchronous);
            client.Connect(5000);
            ready.GetAwaiter().GetResult();
            Completion = ModulePipeWorker.ServeAsync(app, server, server);
        }
        public IModuleWorkerProcess Launch(ModuleRelease release) => this;
        public void Dispose() => client.Dispose();
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task HttpAndWebSocketExchangesStreamThroughOneWorker()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var app = new HttpApp();
        using var launcher = new LocalLauncher(app);
        using var worker = new ModulePipeWorker(launcher, new ModuleRelease("site", "one"));
        byte[] body = new byte[180000];
        Random.Shared.NextBytes(body);
        var request = new ModuleHttpRequest { Method = "POST", Path = "/app/echo", Principal = "operator" };
        request.Query["page"] = "2";
        request.Headers["Content-Type"] = "application/octet-stream";
        using var source = new MemoryStream(body);
        using var sink = new MemoryStream();
        await ModuleHttpBridge.DispatchAsync(worker, request, source, (response, _) =>
        {
            Assert.AreEqual(201, response.StatusCode);
            Assert.AreEqual("application/octet-stream", response.Headers["Content-Type"]);
            return Task.FromResult<Stream>(sink);
        }, ct);
        CollectionAssert.AreEqual(body, sink.ToArray());

        string name = Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var ready = server.WaitForConnectionAsync(ct);
        using var browser = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await browser.ConnectAsync(ct);
        await ready;
        var upgraded = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var relay = ModuleHttpBridge.DispatchAsync(worker, new ModuleHttpRequest { IsWebSocket = true }, Stream.Null,
            (response, _) => { upgraded.TrySetResult(response.StatusCode); return Task.FromResult<Stream>(server); }, ct);
        Assert.AreEqual(101, await upgraded.Task.WaitAsync(ct));
        using var socket = System.Net.WebSockets.WebSocket.CreateFromStream(browser, false, null, TimeSpan.FromSeconds(30));
        byte[] packet = { 1, 2, 3, 4 };
        await socket.SendAsync(packet.AsMemory(), System.Net.WebSockets.WebSocketMessageType.Binary, true, ct);
        var received = new byte[4];
        var message = await socket.ReceiveAsync(received.AsMemory(), ct);
        Assert.AreEqual(4, message.Count);
        CollectionAssert.AreEqual(packet, received);
        await relay.WaitAsync(ct);
    }

    private sealed class HttpApp : ModuleHttpApplication
    {
        public override Task<bool> ReadyAsync(CancellationToken token) => Task.FromResult(true);
        protected override async Task HandleAsync(ModuleHttpContext context, CancellationToken token)
        {
            if (context.Request.IsWebSocket)
            {
                using var ws = await context.AcceptWebSocketAsync(token);
                var buffer = new byte[64];
                var chunk = await ws.ReceiveAsync(buffer.AsMemory(), token);
                await ws.SendAsync(buffer.AsMemory(0, chunk.Count), chunk.MessageType, chunk.EndOfMessage, token);
                return;
            }
            Assert.AreEqual("operator", context.Request.Principal);
            Assert.AreEqual("2", context.Request.Query["page"]);
            var sink = await context.StartAsync(201, new Dictionary<string, string> {
                ["Content-Type"] = context.Request.Headers["content-type"]
            }, token);
            await context.Body.CopyToAsync(sink, token);
        }
    }

    private sealed class UntrustedResponse(string head) : App
    {
        public override async Task DispatchAsync(ModuleExchange exchange, CancellationToken token)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(head);
            byte[] prefix = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(prefix, bytes.Length);
            foreach (var b in prefix.Concat(bytes)) await exchange.Output.WriteAsync(new byte[] { b }, token);
        }
    }

    [TestMethod]
    public async Task RejectsCredentialForwardingAndUntrustedResponseFraming()
    {
        Task<Stream> Start(ModuleHttpResponse _, CancellationToken __) => throw new AssertFailedException("Unexpected response.");
        foreach (var key in new[] { "Authorization", "Cookie", "X-Forwarded-Host", "X-Account", "Connection" })
            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => ModuleHttpBridge.DispatchAsync(new App(),
                new ModuleHttpRequest { Headers = { [key] = "value" } }, Stream.Null, Start));
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() => ModuleHttpBridge.DispatchAsync(new App(),
            new ModuleHttpRequest { Query = { ["code"] = "value" } }, Stream.Null, Start));
        foreach (var bad in new[]
        {
            "{\"StatusCode\":101}", "{\"StatusCode\":700}",
            "{\"StatusCode\":200,\"Headers\":{\"Set-Cookie\":\"invalid\"}}",
            "{\"StatusCode\":200,\"Headers\":{\"Content-Length\":\"12\"}}",
            "{\"StatusCode\":200,\"Headers\":{\"Content-Type\":\"text/plain\\r\\nInjected: value\"}}",
            new string('x', 17000)
        })
            await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
                ModuleHttpBridge.DispatchAsync(new UntrustedResponse(bad), new ModuleHttpRequest(), Stream.Null, Start));
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task PipeWorkerMultiplexesLongStreamsAndCancelsIndividually()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var app = new DuplexApp();
        using var launcher = new LocalLauncher(app);
        using var client = new ModulePipeWorker(launcher, new ModuleRelease("site", "one"));
        Assert.IsTrue(await client.ReadyAsync(deadline.Token));
        using var session = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var blocked = client.DispatchAsync(new ModuleExchange(new byte[] { 0 }, Stream.Null, Stream.Null), session.Token);
        await app.Started.Task.WaitAsync(deadline.Token);
        await Task.WhenAll(Enumerable.Range(1, 8).Select(async index =>
        {
            var bytes = new byte[128 * 1024 + index];
            new Random(index).NextBytes(bytes);
            using var input = new MemoryStream(bytes);
            using var output = new MemoryStream();
            await client.DispatchAsync(new ModuleExchange(new byte[] { (byte)index }, input, output), deadline.Token);
            CollectionAssert.AreEqual(new byte[] { (byte)index }.Concat(bytes).ToArray(), output.ToArray());
        }));
        session.Cancel();
        try { await blocked; Assert.Fail("Expected cancellation."); } catch (OperationCanceledException) { }
        await app.Released.Task.WaitAsync(deadline.Token);
        var failure = await Assert.ThrowsExceptionAsync<IOException>(() =>
            client.DispatchAsync(new ModuleExchange(new byte[] { 99 }, Stream.Null, Stream.Null), deadline.Token));
        Assert.IsFalse(failure.Message.Contains("private-worker-error"));
        await Assert.ThrowsExceptionAsync<ArgumentException>(() =>
            client.DispatchAsync(new ModuleExchange(new byte[65537], Stream.Null, Stream.Null), deadline.Token));
        app.Healthy = false;
        Assert.IsFalse(await client.ReadyAsync(deadline.Token));
        app.Healthy = true;
        Assert.IsTrue(await client.ReadyAsync(deadline.Token));
        client.Dispose();
        await launcher.Completion.WaitAsync(deadline.Token);
    }
}
