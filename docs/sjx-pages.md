# Server-rendered .sjx pages

A website can install trusted templates and render them on an existing HTTP route. The application compiles the handlers as part of its normal build. The template selects handlers by their registered names. The renderer has no file lookup, code interpreter, reflection expressions or network listener.

## Host integration

Use one `SjxPages` instance per site. Keep one `SjxDatabaseCache` open for its lifetime when rendered output should survive a service restart. The host supplies the administrator check, per-request authorization and registered application handlers.

~~~csharp
using var cache = new SjxDatabaseCache(privateDatabasePath);
var pages = new SjxPages(IsCurrentAdministrator, Authorize,
    cacheLifetime: TimeSpan.FromMinutes(2),
    maxCacheBytes: 4 * 1024 * 1024, database: cache);

pages.Register("DisplayName", async (request, token) =>
    await Accounts.ReadDisplayNameAsync(request.Identity.AccountId, token));
pages.Register("SignedIn", (request, token) =>
    Task.FromResult<string?>(request.Identity.IsAuthenticated ? "true" : "false"));

const string route = "/account.sjx";
const string template = """
    {{#if SignedIn}}
      <h1>Welcome, {{DisplayName}}</h1>
    {{else}}
      <a href="/sign-in">Sign in</a>
    {{/if}}
    """;
pages.ValidateSource(verifiedAdministrator, template);
var revision = pages.ReplaceSource(verifiedAdministrator, route, template);

// Inside a request handler, after resolving the trusted site and route
var html = await pages.RenderAsync(requestHandle, route, dataRevision, cancellationToken);
~~~

The host supplies an opaque request handle and resolves it to live server state. `Authorize(handle, route)` returns a new `SjxIdentity(stableAccountId, scopeRevision)` for an authorized account, `SjxIdentity.Anonymous` for a public request or `null` to deny access. Always derive the account and permission revision from trusted server data. Use a unique account identifier that cannot be inherited by a recycled username. Keep session credentials, email addresses and bearer values out of revision fields. A handler may use `request.Credential` to find the request state. Never render that handle.

Authenticate administrators before allowing source operations. Creation uses a null expected revision. Read the current `SjxSource` through `ReadSource` and supply its `Revision` to replace an existing template. The revision is the lowercase SHA-256 digest of strict UTF-8 template bytes. Invalid changes preserve the deployed template. Store reviewed source under the site's publishing authority and reinstall it on startup. Never expose raw .sjx files through a static-file route. Only trusted administrators should author literal HTML, links and scripts.

## Syntax and output

- `{{DisplayName}}` invokes the registered handler and HTML-encodes the result. Handler names are case-sensitive ASCII identifiers beginning with a letter or underscore, up to 64 characters. The rest may include digits.
- `{{#if SignedIn}}…{{else}}…{{/if}}` renders only the chosen branch. The else branch is optional. Null, whitespace, zero written as `0`, and the word `false` in any casing are false. Each referenced handler runs at most once per render.
- `\{{Name}}` writes the literal text `{{Name}}`. Ordinary single braces and closing braces are literal. Unrecognized handler names, calls, nested member access and malformed conditions fail validation.

Place dynamic values only in HTML text and safe quoted text attributes. HTML escaping does not validate URL schemes or encode values for inline JavaScript, CSS, event handlers and raw markup. Apply the host's content security policy. Serve private responses as UTF-8 HTML with `Cache-Control: private, no-store`. Do not send template text, traces or handler exceptions to visitors.

Templates have a limit of 1,048,576 UTF-16 code units, 4,096 tags and 32 nested conditions. The rendered output and total handler values each have a limit of 2,097,152 UTF-16 code units.

## Cache behavior

Every request is authorized before a cache lookup. A miss is authorized again after its asynchronous handlers finish. Keys include verified account ID, permission revision, route, source digest and the host's data revision. Include the compiled handler version and every output-dependent input in that revision, including language, tenant, permissions and data version. For request-specific output such as forms with anti-forgery values, or whenever a reliable revision is unavailable, pass an empty data revision. Anonymous, denied, failed and cancelled requests never publish output to the cache.

The cache uses an absolute lifetime and evicts least-recently-used entries to maintain its estimated memory budget. Account, route and global invalidations use `InvalidateUser`, `InvalidateRoute` and `ClearCache`. Each rejects affected in-progress renders. Changing a page removes its previous output. Changing a user's permission scope or a data version immediately selects a different key. Use a fresh revision whenever the underlying content changes, including across process restarts.

For persistence, assign a dedicated local database path, a stable protected DataServer encryption identity and exclusive service permissions. Use one writer per database. Startup loads the cache into memory and discards expired or oversized rows. Reinstalling the same reviewed source allows matching rows to serve authorized requests immediately. Rendering does not require a database read. Writes run in the background. Await `cache.FlushAsync()` when a durable invalidation is required, and dispose the cache after requests finish at shutdown. Preserve the database's logical path and encryption identity across upgrades.
