# Hosting multiple websites with live updates

`SocketJack.Hosting.WebsiteHost` routes requests from your existing listeners. Each registered mount has a `ModuleSupervisor` that owns its active worker, a factory for the previous release and any workers still serving sessions.

## Run the process example

The .NET 11 fixture starts a worker, switches releases, sends a streamed request to each generation, rejects an unhealthy candidate and rolls back. It uses a trusted copy of the test executable under the current user to exercise the transport. It makes no system security changes.

```powershell
dotnet run --project Tests/WebsiteWorkerFixture -c Release -p:BuildPackage=false -p:DocumentationFile= -- --self-test
```

Running the resulting app without arguments starts its HTTP echo worker on inherited binary standard input and output. An application entry point can use the same pattern.

```csharp
using SocketJack.Hosting;

using var app = new MyWebsite();
await ModulePipeWorker.ServeAsync(app, Console.OpenStandardInput(), Console.OpenStandardOutput());

sealed class MyWebsite : ModuleHttpApplication
{
    public override Task<bool> ReadyAsync(CancellationToken token)
        => Task.FromResult(true); // Check real dependencies here.

    protected override async Task HandleAsync(ModuleHttpContext context, CancellationToken token)
    {
        if (context.Request.Method != "GET")
        {
            await context.StartAsync(405, token: token);
            return;
        }
        var output = await context.StartAsync(200,
            new Dictionary<string, string> { ["Content-Type"] = "text/plain; charset=utf-8" }, token);
        await output.WriteAsync("Available"u8.ToArray(), token);
    }
}
```

Keep standard output exclusively for the binary protocol. A WebSocket handler can call `await context.AcceptWebSocketAsync(token)` once for an approved upgrade. Use `context.Body` for HTTP request bodies. Readiness should complete within the 30-second launch deadline and leave persistent data untouched.

## Register and switch releases

The following host code takes a trusted `IModuleWorkerLauncher` and administrator-approved identifiers. The release factory must recreate the same verified files for rollback.

```csharp
using var host = new WebsiteHost();
var shop = host.Register("catalog", "store.example", 443, "/shop");
var support = host.Register("support", "help.example", 443);
await shop.ActivateAsync(releaseId, ct => Task.FromResult<IWebsiteModule>(
    new ModulePipeWorker(launcher, new ModuleRelease(shop.SiteId, releaseId))),
    expectedActive: shop.ActiveRelease, token: cancellationToken,
    stillApproved: () => CommitIfStillAuthorized(releaseId));
```

- Use the authoritative domain, actual listener port and canonical decoded path in `host.Resolve`. Reserve administrative and authentication paths before user routing. Match the longest whole path prefix. Return an unavailable status for disabled or unready mounts.
- Authenticate the caller, then hold `using var lease = site.Acquire()` until dispatch completes, including response streaming and upgraded connections. For a logical session spanning multiple requests use `site.Acquire(verifiedSessionId)` and call `site.EndSession(verifiedSessionId)` on expiry. Validate authorization on every request, including pinned sessions.
- Pass a `ModuleHttpRequest` with the verified principal to `ModuleHttpBridge.DispatchAsync`. Select fields via `AllowsHeader` and `AllowsQuery`. Keep cookies, bearer tokens, sign-in traffic and credential-bearing bodies at the host boundary. Validate the origin and anti-forgery requirements before forwarding mutations.
- The host callback receives a validated response head. Set response status and allowed headers, returning the body stream. For status 101, verify the WebSocket handshake and return the raw upgraded duplex stream. Disable caching for personalized responses. Use a dedicated browser origin for sites that must be isolated from one another.
- The authority callback must atomically check the administrator, expected source revision and active release, then persist the new selection. Its success commits the release. Refusal leaves the previous worker active. Use the same guard on `RollbackAsync` and verify the saved release again on service startup.
- At the generation limit, promotions wait for live sessions to drain by returning an error to the publisher. Schedule a retry after a slot becomes available. Isolate application state in host-owned services with stable storage and API contracts.

## Windows worker isolation

1. Provision a dedicated non-administrator Windows account per site and another for builds. Keep each account separate from the publishing authority and listener. Grant batch logon if using `WindowsModuleLauncher.LogonBatch`. Use an isolated service session and restrict network access with machine policy.
2. Assign each worker read and execute access to its verified release and runtime. Grant write access directly to that worker SID only for its private temporary and application data directories. Exclude Everyone write grants. The restricting list contains the worker SID and the World SID used for runtime initialization, following the [Windows restricted service model](https://learn.microsoft.com/en-us/windows/win32/api/winsvc/ns-winsvc-service_sid_info). A write must pass the original token check and the restricting list check. An Everyone grant can satisfy both. Prevent replacement through parent directories or links. Keep web roots, release pointers, credentials, build inputs and account stores outside worker write access.
3. Provide `WindowsModuleLauncher` with the pinned account SID, a fresh primary token factory and a trusted mapping from logical release IDs to `ModuleProcessSpec`. Supply absolute executable and working paths on a local fixed drive and separate arguments. Assign private `TEMP` and `TMP` through `spec.Environment`. Resolve credentials from protected storage in the broker, keeping them out of arguments and worker environments.
4. The trusted Windows service must satisfy [CreateProcessAsUser requirements](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-createprocessasuserw). A [restricted token](https://learn.microsoft.com/en-us/windows/win32/api/securitybaseapi/nf-securitybaseapi-createrestrictedtoken), explicit [inherited handle list](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-updateprocthreadattribute) and kill-on-close job are established before execution. Launch errors are fatal. A different operating system requires its own isolated launcher.
5. In a test environment, verify the live process SID, attempt denied writes to release files, confirm permitted writes to private data and check that closing the worker terminates its descendants. Verify identity isolation separately from the transport example.
