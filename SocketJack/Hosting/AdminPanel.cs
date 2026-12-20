#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SocketJack.Net;

namespace SocketJack.Hosting
{
    /// <summary>
    /// Embedded hosting console. Use a single instance per private server storage directory.
    /// The application identity store is independent of SQL users and roles.
    /// </summary>
    public sealed partial class AdminPanel
    {
        private readonly string path;
        private readonly object gate = new object();
        private State data;
        private readonly Dictionary<string, Session> sessions = new Dictionary<string, Session>();
        private readonly Queue<DateTimeOffset> attempts = new Queue<DateTimeOffset>();
        private const string Cookie = "__Host-SocketJackAdmin";
        private static readonly Lazy<string> Page = new Lazy<string>(() =>
        {
            using var stream = typeof(AdminPanel).Assembly.GetManifestResourceStream("SocketJack.Html.HostingAdmin.html")
                ?? throw new InvalidOperationException("Missing embedded hosting console.");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        });

        /// <summary>Immutable, embedded UI for hosts using their own authenticated HTTP adapter.</summary>
        public static string Html => Page.Value;

        /// <summary>Optional replacement for administrative site, domain, source and build operations.
        /// Receives the authenticated administrator name, followed by the parsed request.
        /// Return a JSON-serializable object with rows, actions and metrics. Never called for ordinary accounts.</summary>
        public Func<string, JsonElement, object>? HostingAction { get; set; }

        /// <summary>Trusted DNS integration that verifies the TXT name and exact value. Without it domains remain pending.</summary>
        public Func<string, string, bool>? VerifyTxt { get; set; }

        /// <summary>Opens a private state directory outside any served root. Protect it at the operating system level.</summary>
        public AdminPanel(string dataDirectory)
        {
            if (string.IsNullOrWhiteSpace(dataDirectory)) throw new ArgumentException(nameof(dataDirectory));
            var directory = Directory.CreateDirectory(Path.GetFullPath(dataDirectory));
            path = Path.Combine(directory.FullName, "hosting-admin.json");
            try
            {
                data = JsonSerializer.Deserialize<State>(File.ReadAllBytes(path)) ?? throw new InvalidDataException();
            }
            catch (FileNotFoundException) { data = new State(); }
        }

        /// <summary>Provisions the first administrator locally, exactly once. There is no HTTP bootstrap route.</summary>
        public void Bootstrap(string username, string password)
        {
            lock (gate)
            {
                if (data.Users.Count != 0) throw new InvalidOperationException("Administrator already provisioned.");
                var user = CreateUser(username, password, true);
                Change(user.Id, "bootstrap", user.Id, next => next.Users.Add(user));
            }
        }

        /// <summary>Maps /Admin and /Account/Hosting for a single absolute HTTPS origin.
        /// The host must terminate HTTPS itself or use a trusted TLS reverse proxy.</summary>
        public void Register(MutableTcpServer server, string httpsOrigin)
        {
            if (server == null) throw new ArgumentNullException(nameof(server));
            if (!Uri.TryCreate(httpsOrigin, UriKind.Absolute, out var origin) || origin.Scheme != "https"
                || origin.UserInfo != "" || origin.PathAndQuery != "/" || origin.Fragment.Length != 0)
                throw new ArgumentException("An HTTPS origin is required.", nameof(httpsOrigin));

            lock (gate)
            {
                if (managementHost != null)
                    throw new InvalidOperationException("This panel already has a management origin.");
                server.ClaimHostingAdmin();
                managementHost = origin.IdnHost.TrimEnd('.');
            }
            foreach (string route in new[] { "/Admin", "/Admin/", "/Account/Hosting", "/Account/Hosting/" })
                server.Map("GET", route, (_, req, ct) => Shell(req, origin));
            server.Map("POST", "/Admin/api/hosting", (_, req, ct) => Api(req, origin, true));
            server.Map("POST", "/Account/Hosting/api", (_, req, ct) => Api(req, origin, false));
        }

        private static bool HostAccepted(HttpRequest req, Uri origin)
        {
            req.Context.Response.Headers["Cache-Control"] = "private, no-store";
            req.Context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            if (string.Equals(req.Host, origin.Authority, StringComparison.OrdinalIgnoreCase)) return true;
            req.Context.StatusCode = "421 Misdirected Request";
            return false;
        }

        private static object Shell(HttpRequest req, Uri origin)
        {
            if (!HostAccepted(req, origin)) return "";
            req.Context.Response.Headers["Content-Security-Policy"] =
                "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            req.Context.ContentType = req.Context.Response.ContentType = "text/html";
            return Html;
        }

        private object Api(HttpRequest req, Uri origin, bool admin)
        {
            req.Context.ContentType = "application/json";
            string Error(string status, string error)
            {
                req.Context.StatusCode = status;
                return JsonSerializer.Serialize(new { error });
            }
            if (!HostAccepted(req, origin)) return "";
            if (!req.Headers.TryGetValue("Origin", out var from) ||
                !string.Equals(from, origin.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) ||
                !req.Headers.TryGetValue("X-SocketJack-Admin", out var marker) || marker != "1" ||
                !req.Headers.TryGetValue("Content-Type", out var mime) ||
                !string.Equals(mime.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase))
                return Error("403 Forbidden", "Use the server's own management page.");
            if (req.ContentLength > 2 * 1024 * 1024 || (req.Body?.Length ?? 0) > 2 * 1024 * 1024)
                return Error("413 Content Too Large", "Request too large.");
            var token = req.Headers.TryGetValue("Cookie", out var cookies)
                ? cookies.Split(';').Select(v => v.Trim()).FirstOrDefault(v => v.StartsWith(Cookie + "=", StringComparison.Ordinal))?.Substring(Cookie.Length + 1)
                : null;
            try
            {
                using var json = JsonDocument.Parse(req.Body ?? "", new JsonDocumentOptions { MaxDepth = 12 });
                var body = json.RootElement;
                var action = Command(body);
                lock (gate)
                {
                    var now = DateTimeOffset.UtcNow;
                    foreach (var key in sessions.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToArray())
                        sessions.Remove(key);
                    if (action == "login")
                    {
                        while (attempts.Count > 0 && now - attempts.Peek() > TimeSpan.FromMinutes(1)) attempts.Dequeue();
                        if (attempts.Count >= 30) return Error("429 Too Many Requests", "Please try again in a minute.");
                        attempts.Enqueue(now);
                        var name = Text(body, "username", 64);
                        var user = data.Users.FirstOrDefault(u => Same(u.Id, name));
                        var secret = Text(body, "password", 512, preserve: true);
                        byte[] hash = Derive(secret, user?.Salt ?? new byte[16]);
                        if (user == null || !user.Enabled || (admin && !user.Admin) ||
                            !CryptographicOperations.FixedTimeEquals(user.Hash, hash))
                            return Error("401 Unauthorized", "Authentication failed.");
                        if (sessions.Count >= 4096) return Error("503 Service Unavailable", "Session capacity reached.");
                        Change(user.Id, "login", user.Id, next => next.Users.Single(u => u.Id == user.Id).LastSeen = now);
                        if (token != null) sessions.Remove(token);
                        token = RandomId();
                        sessions.Add(token, new Session(user.Id, now.AddMinutes(30)));
                        req.Context.Response.Headers["Set-Cookie"] = Cookie + "=" + token + "; Secure; HttpOnly; Path=/; SameSite=Strict; Max-Age=1800";
                        return JsonSerializer.Serialize(new { user = user.Id });
                    }
                    if (token == null || !sessions.TryGetValue(token, out var session))
                        return Error("401 Unauthorized", "Please sign in.");
                    if (action == "logout")
                    {
                        sessions.Remove(token);
                        req.Context.Response.Headers["Set-Cookie"] = Cookie + "=; Secure; HttpOnly; Path=/; SameSite=Strict; Max-Age=0";
                        return "{}";
                    }
                    var caller = data.Users.Single(u => u.Id == session.User);
                    if (!caller.Enabled || (admin && !caller.Admin)) throw new UnauthorizedAccessException();
                    return JsonSerializer.Serialize(Dispatch(caller.Id, body, action, admin, caller.Hosting));
                }
            }
            catch (UnauthorizedAccessException) { return Error("403 Forbidden", "Access denied."); }
            catch (JsonException) { return Error("400 Bad Request", "Invalid request."); }
            catch (InputException ex) { return Error("400 Bad Request", ex.Message); }
            catch (Exception) { return Error("503 Service Unavailable", "Operation unavailable. Refresh to check the current state."); }
        }

        /// <summary>Trusted host integration only. The host must enforce administrator authentication,
        /// authorization, origin and CSRF checks before calling this API on each request.</summary>
        public object ExecuteAsAdministrator(string actor, JsonElement request)
        {
            if (string.IsNullOrWhiteSpace(actor) || actor.Length > 128 || actor.Any(char.IsControl))
                throw new UnauthorizedAccessException();
            lock (gate) return Dispatch(actor, request, Command(request), true, true);
        }

        private static string Command(JsonElement request)
        {
            if (request.ValueKind != JsonValueKind.Object || request.EnumerateObject()
                .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1)) throw new InputException();
            return Text(request, "action", 40);
        }

        private static string Text(JsonElement body, string name, int limit, bool preserve = false)
        {
            if (!body.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.String)
                throw new InputException();
            string value = field.GetString()!;
            if (!preserve) value = value.Trim();
            if (value.Length < 1 || value.Length > limit || value.IndexOf('\0') >= 0) throw new InputException();
            return value;
        }

        private static bool Flag(JsonElement body, string name)
        {
            if (!body.TryGetProperty(name, out var value) || (value.ValueKind != JsonValueKind.True && value.ValueKind != JsonValueKind.False))
                throw new InputException();
            return value.GetBoolean();
        }

        private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        private sealed class InputException : ArgumentException
        {
            public InputException(string message = "Check the submitted fields.") : base(message) { }
        }

        private static string RandomId() { var bytes = new byte[32]; RandomNumberGenerator.Fill(bytes); return Convert.ToBase64String(bytes)
            .TrimEnd('=').Replace('+', '-').Replace('/', '_'); }

        private static byte[] Derive(string password, byte[] salt)
        {
#if NET8_0_OR_GREATER
            return Rfc2898DeriveBytes.Pbkdf2(password, salt, 600000, HashAlgorithmName.SHA256, 32);
#else
            using var kdf = new Rfc2898DeriveBytes(password, salt, 600000, HashAlgorithmName.SHA256);
            return kdf.GetBytes(32);
#endif
        }

        private static User CreateUser(string username, string password, bool admin)
        {
            if (username.Length < 1 || username.Length > 64 ||
                username.Any(c => !char.IsLetterOrDigit(c) && "._@-".IndexOf(c) < 0))
                throw new InputException("Choose a valid username.");
            if (password.Length < 15 || password.Length > 512 || string.IsNullOrWhiteSpace(password))
                throw new InputException("Use a passphrase of 15 to 512 characters.");
            var salt = new byte[16];
            RandomNumberGenerator.Fill(salt);
            return new User { Id = username, Admin = admin, Salt = salt, Hash = Derive(password, salt) };
        }

        private void Change(string actor, string action, string target, Action<State> edit)
        {
            // A failed save must leave the current authorizations and release metadata untouched.
            var next = JsonSerializer.Deserialize<State>(JsonSerializer.SerializeToUtf8Bytes(data))!;
            edit(next);
            next.Audit.Insert(0, new Event { Actor = actor, Action = action, Target = target });
            if (next.Audit.Count > 2000) next.Audit.RemoveRange(2000, next.Audit.Count - 2000);
            var pending = path + ".pending";
            using (var stream = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, next);
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(pending, path, null);
            else File.Move(pending, path);
            data = next;
        }

        private sealed class Session
        {
            public string User { get; }
            public DateTimeOffset Expires { get; }
            public Session(string user, DateTimeOffset expires) { User = user; Expires = expires; }
        }

        private sealed class State
        {
            public List<User> Users { get; set; } = new List<User>();
            public List<Event> Audit { get; set; } = new List<Event>();
            public List<Ticket> Tickets { get; set; } = new List<Ticket>();
            public List<Site> Sites { get; set; } = new List<Site>();
        }

        private sealed class User
        {
            public string Id { get; set; } = "";
            public byte[] Salt { get; set; } = Array.Empty<byte>();
            public byte[] Hash { get; set; } = Array.Empty<byte>();
            public bool Enabled { get; set; } = true;
            public bool Admin { get; set; }
            public bool Hosting { get; set; }
            public long Bandwidth { get; set; }
            public long Storage { get; set; }
            public DateTimeOffset? LastSeen { get; set; }
        }

        private sealed class Event
        {
            public DateTimeOffset Time { get; set; } = DateTimeOffset.UtcNow;
            public string Actor { get; set; } = "";
            public string Action { get; set; } = "";
            public string Target { get; set; } = "";
        }
    }
}
