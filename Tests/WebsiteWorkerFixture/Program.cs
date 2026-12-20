using System.Diagnostics;
using System.Reflection;
using System.Text;
using SocketJack.Hosting;

if (args.Length == 0 || args is ["--worker", "blue" or "green" or "unhealthy"])
{
    using var app = new EchoModule(args.Length == 0 ? "blue" : args[1]);
    await ModulePipeWorker.ServeAsync(app, Console.OpenStandardInput(), Console.OpenStandardOutput());
    return;
}

if (args is not ["--self-test"]) throw new ArgumentException("Specify --self-test or --worker blue.");
using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
using var host = new WebsiteHost();
int hostId = Environment.ProcessId;
var site = host.Register("sample", "sample.test", 8080);
var launcher = new FixtureLauncher();
Task Activate(string version, string? expected) => site.ActivateAsync(version, _ =>
    Task.FromResult<IWebsiteModule>(new ModulePipeWorker(launcher, new ModuleRelease(site.SiteId, version))), expected, limit.Token);

async Task Verify(ModuleLease lease, string expected)
{
    byte[] bytes = new byte[256 * 1024 + 75];
    Random.Shared.NextBytes(bytes);
    using var input = new MemoryStream(bytes);
    using var output = new MemoryStream();
    await ModuleHttpBridge.DispatchAsync(lease.Module, new ModuleHttpRequest { Method = "POST", Path = "/echo" },
        input, (response, _) => response.StatusCode == 200 ? Task.FromResult<Stream>(output)
            : throw new InvalidDataException("Unexpected status."), limit.Token);
    if (!output.ToArray().SequenceEqual(Encoding.UTF8.GetBytes(expected + "\n").Concat(bytes)))
        throw new InvalidDataException("Unexpected worker response.");
}

await Activate("blue", null);
using (var original = site.Acquire("channel"))
{
    await Verify(original, "blue");
    await Activate("green", "blue");
    using (var current = site.Acquire()) await Verify(current, "green");
    using (var pinned = site.Acquire("channel")) await Verify(pinned, "blue");
    try { await Activate("unhealthy", "green"); }
    catch (InvalidOperationException) when (site.ActiveRelease == "green") { }
    if (site.ActiveRelease != "green") throw new InvalidOperationException("Unhealthy release became active.");
    await site.RollbackAsync("green", limit.Token);
    using var restored = site.Acquire();
    await Verify(restored, "blue");
    site.EndSession("channel");
}
if (hostId != Environment.ProcessId || site.LiveGenerations != 1 || launcher.Starts != 3)
    throw new InvalidOperationException("Unexpected process or generation counts.");
Console.WriteLine("PASS: three isolated pipe transports, unchanged host, sticky session, streamed body, readiness rejection and rollback.");

sealed class EchoModule(string version) : ModuleHttpApplication
{
    public override Task<bool> ReadyAsync(CancellationToken token) => Task.FromResult(version != "unhealthy");
    protected override async Task HandleAsync(ModuleHttpContext context, CancellationToken token)
    {
        var stream = await context.StartAsync(200,
            new Dictionary<string, string> { ["Content-Type"] = "application/octet-stream" }, token);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(version + "\n"), token);
        await context.Body.CopyToAsync(stream, token);
    }
}

// Exercise the transport using only this trusted test executable. No credential changes or OS
// isolation are attempted here. A service must supply a separate, restricted worker identity.
sealed class FixtureLauncher : IModuleWorkerLauncher
{
    internal int Starts;
    public IModuleWorkerProcess Launch(ModuleRelease release)
    {
        if (release.SiteId != "sample" || release.ReleaseId is not ("blue" or "green" or "unhealthy"))
            throw new InvalidOperationException("Unknown fixture version.");
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("No process executable.");
        var start = new ProcessStartInfo(path)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--worker");
        start.ArgumentList.Add(release.ReleaseId);
        var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start worker.");
        Starts++;
        return new FixtureProcess(process);
    }
}

sealed class FixtureProcess(Process process) : IModuleWorkerProcess
{
    public Stream ToWorker => process.StandardInput.BaseStream;
    public Stream FromWorker => process.StandardOutput.BaseStream;
    public void Dispose()
    {
        using (process)
        {
            ToWorker.Dispose();
            if (!process.WaitForExit(2500)) { process.Kill(true); process.WaitForExit(); }
        }
    }
}
