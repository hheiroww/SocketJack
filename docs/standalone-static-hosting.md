# Host static websites with the embedded console

The hosting console in SocketJack.dll includes its own application accounts, tickets, website and domain catalog, static source revisions, diagnostics, deployment history and rollback. The [module host](website-hosting.md) is the separate interface for server code and worker processes.

## Attach to a server

Use a single panel instance for a private state directory on a local drive. Restrict the directory and its parents to the trusted hosting service. Keep the entire directory outside document roots, build workspaces and user-writable directories. The directory contains password hashes, private tickets and site snapshots. The host must enforce permissions and backup retention.

Configure TLS for a dedicated management origin and each approved tenant domain. Validate the incoming host against that TLS binding at the HTTPS listener or trusted proxy. Preserve the original Host header. Only expose the following handler to requests already checked by that listener. Reserve administrative paths before tenant routing.

```csharp
using SocketJack.Hosting;
using SocketJack.Net;
using System.Threading;

static AdminPanel ConfigureHosting(MutableTcpServer server, string stateDirectory,
    Func<string, string, bool> verifyDomainRecord)
{
    var panel = new AdminPanel(stateDirectory) { VerifyTxt = verifyDomainRecord };
    panel.Register(server, "https://admin.example.test");
    server.EnabledProtocols.Add(MutableTcpProtocols.Http);
    server.OnHttpRequest += (NetworkConnection connection, ref HttpContext context, CancellationToken ct) =>
    {
        if (panel.TryServeStatic(context.Request)) return;
        // Continue the host's ordinary fallback here.
    };
    return panel;
}
```

Before exposing a new server, call `panel.Bootstrap(username, passphrase)` once from a local setup program using a secret supplied securely by the operator. The passphrase must be 15–512 characters. Existing stores reject repeat setup. Application administrators are independent of SQL accounts. Use the hosting console or the legacy SQL console for `/Admin`, one per server.

## Create and publish

1. Sign in at `/Admin`. Create a website under **Websites**. Use a unique site ID, a tenant domain, a path prefix such as `/` or `/news`, and the `main` branch.
2. Under **Domains**, add the displayed TXT record to DNS. The host's trusted verifier receives the full TXT owner name and exact challenge value. Require a matching value for that name. The default denies verification. Pending claims cannot receive traffic. The management domain is reserved.
3. Choose **Source control**, enter the site ID and `main`, then **Add file**. Create `index.html` with nonempty static content and a commit message. The authenticated administrator's commit authorizes that exact revision.
4. Check **Deployments** and **Error reports**. Start the website once the domain is verified. The live selection persists across service restarts. Each later valid commit switches the selected snapshot while existing responses retain their original bytes.
5. Roll back from **Deployments**. The server checks the expected active release and the prior snapshot before switching. The source head remains unchanged. A stale edit must be reloaded and compared before committing.

Use **Manage users** to enable hosting for an account. New users start with hosting disabled. Changing permissions revokes that user's existing sessions. Hosting users can create stopped sites and manage their own domain claims under `/Account/Hosting`. Administrators can see all sites. Only active administrators can change source, publish, start a site or roll back.

## Serving and limits

- `TryServeStatic` handles GET and HEAD for a verified, enabled, exact tenant domain and whole path prefix. It returns false without changing unrelated responses. Unknown files inside a matched mount return 404. Call it from the host's fallback handler and stop further processing when it returns true.
- The static store supports UTF-8 `.html`, `.css` and `.txt` assets. File paths are relative URL keys. Directory requests use `index.html`. Each file is limited to 512 KiB and each snapshot to 256 files and 4 MiB. The response includes a sandbox policy blocking scripts, forms, embedded frames and external data access. A static check validates entry presence, names and content limits. It does not compile server code.
- A failed check leaves the prior release selected. The error report identifies the revision, diagnostic code and asset. The console exposes the latest 25 revisions of static errors per site, up to 500 entries overall.
- A custom `HostingAction` replaces the built-in hosting operations. That integration must provide authorization, source and publishing policy for its own storage. Direct calls to `ExecuteAsAdministrator` are for trusted, independently authenticated host adapters only.
- Populate the bounded analytics window using `RecordRequest` after completing a request. Use a route template and an optional pseudonymous visitor ID. Avoid credentials, query strings and identifying URL segments. The application can retrieve account limits through `Limits` and enforce them in its bandwidth and storage services.
