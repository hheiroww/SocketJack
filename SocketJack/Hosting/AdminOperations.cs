#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;

namespace SocketJack.Hosting
{
    public sealed partial class AdminPanel
    {
        private static readonly string[] HostingCommands =
        {
            "sites", "sites.create", "sites.start", "sites.stop", "domains", "domains.add", "domains.verify",
            "domains.remove", "source", "source.read", "source.commit", "deployments", "errors", "rollback"
        };

        /// <summary>Provides the approved route catalog to the host, never unverified claims.</summary>
        public IReadOnlyList<(string Site, string Domain, string Prefix)> ActiveRoutes()
        {
            lock (gate) return data.Sites.Where(s => s.Enabled)
                .SelectMany(s => s.Domains.Where(d => d.Verified && TenantDomain(d.Name)).Select(d => (s.Id, d.Name, s.Prefix))).ToArray();
        }

        /// <summary>Retrieve the current account's bandwidth and storage limits. Zero means no configured limit.</summary>
        public (long MonthlyBytes, long StorageBytes) Limits(string account)
        {
            lock (gate)
            {
                var user = data.Users.FirstOrDefault(u => u.Enabled && Same(u.Id, account)) ?? throw new UnauthorizedAccessException();
                return (user.Bandwidth, user.Storage);
            }
        }

        private object Dispatch(string actor, JsonElement body, string action, bool admin, bool hosting)
        {
            if (HostingCommands.Contains(action))
            {
                if (!admin && (!hosting || !(action == "sites" || action == "sites.create" || action == "domains"
                    || action == "domains.add" || action == "domains.verify" || action == "domains.remove")))
                    throw new UnauthorizedAccessException();
                if (HostingAction is { } provider)
                {
                    // Never let a hosting-only user call an administrator's provider.
                    if (!admin) throw new UnauthorizedAccessException();
                    return provider(actor, body);
                }
                return WebsiteCommand(actor, body, action, admin);
            }
            if (action == "tickets" || action == "tickets.create" || action == "tickets.reply" ||
                action == "tickets.read" || (admin && action == "tickets.update"))
                return TicketCommand(actor, body, action, admin);
            if (!admin) throw new UnauthorizedAccessException();
            switch (action)
            {
                case "overview":
                    return new
                    {
                        user = actor, localSession = true,
                        metrics = new Dictionary<string, int>
                        {
                            ["Websites"] = data.Sites.Count,
                            ["Accounts"] = data.Users.Count,
                            ["Open tickets"] = data.Tickets.Count(t => !t.Archived && t.Status != "Resolved"),
                            ["Active sessions"] = sessions.Count
                        },
                        rows = data.Audit.Take(12).Select(e => new { time = e.Time, account = e.Actor, action = e.Action, target = e.Target }).ToArray()
                    };
                case "audit":
                case "alerts":
                    return new { rows = data.Audit.Where(e => action == "audit" || e.Action == "users.create" || e.Action == "signup")
                        .Select(e => new { time = e.Time, account = e.Actor, action = e.Action, target = e.Target }).ToArray() };
                case "security":
                    return new
                    {
                        metrics = new Dictionary<string, int>
                        {
                            ["Enabled administrators"] = data.Users.Count(u => u.Enabled && u.Admin),
                            ["Disabled accounts"] = data.Users.Count(u => !u.Enabled),
                            ["Active sessions"] = sessions.Count
                        },
                        rows = sessions.Values.Select(s => new { id = s.User, expires = s.Expires }).ToArray(),
                        actions = new[] { "users.revoke" }
                    };
                case "users":
                    return new
                    {
                        rows = data.Users.Select(u => new { id = u.Id, enabled = u.Enabled, admin = u.Admin, hosting = u.Hosting,
                            bandwidth = u.Bandwidth, storage = u.Storage, lastSeen = u.LastSeen }).ToArray(),
                        actions = new[] { "users.create", "users.update", "users.hosting", "users.revoke" }
                    };
                case "users.create":
                    var user = CreateUser(Text(body, "id", 64), Text(body, "password", 512, true), false);
                    if (data.Users.Any(u => Same(u.Id, user.Id))) throw new InputException("Username already exists.");
                    Change(actor, action, user.Id, next => next.Users.Add(user));
                    return new { message = "Account created with hosting disabled." };
                case "users.update":
                case "users.hosting":
                case "users.revoke":
                    var id = Text(body, "id", 64);
                    Change(actor, action, id, next =>
                    {
                        var target = next.Users.FirstOrDefault(u => Same(u.Id, id)) ?? throw new InputException();
                        if (action == "users.hosting") target.Hosting = Flag(body, "hosting");
                        if (action != "users.update") return;
                        target.Enabled = Flag(body, "enabled");
                        target.Admin = Flag(body, "admin");
                        target.Storage = Quota(body, "storage");
                        target.Bandwidth = Quota(body, "bandwidth");
                        if (!next.Users.Any(u => u.Admin && u.Enabled))
                            throw new InputException("Keep at least one enabled administrator.");
                    });
                    foreach (var key in sessions.Where(p => Same(p.Value.User, id)).Select(p => p.Key).ToArray()) sessions.Remove(key);
                    return new { message = "Updated. Existing sessions for this account have been revoked." };
                case "traffic":
                case "logs":
                    return Analytics(action);
                default:
                    throw new InputException("Unknown administration operation.");
            }
        }

        private static long Quota(JsonElement body, string key)
        {
            if (!body.TryGetProperty(key, out var field) || field.ValueKind != JsonValueKind.Number ||
                !field.TryGetInt64(out long n) || n < 0 || n > 9007199254740991L)
                throw new InputException("Enter an exact, non-negative number of bytes.");
            return n;
        }

        private sealed class Site
        {
            public string Id { get; set; } = "";
            public string Owner { get; set; } = "";
            public string Prefix { get; set; } = "/";
            public StaticRelease? Active { get; set; }
            public StaticRelease? Previous { get; set; }
            public bool Enabled { get; set; }
            public List<Domain> Domains { get; set; } = new List<Domain>();
        }

        private sealed class Domain
        {
            public string Name { get; set; } = "";
            public string Challenge { get; set; } = "";
            public bool Verified { get; set; }
        }

        private string DomainName(JsonElement body)
        {
            string name;
            try { name = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(Text(body, "domain", 253)).ToLowerInvariant(); }
            catch (ArgumentException) { throw new InputException("Enter a complete DNS name."); }
            if (!name.Contains(".") || name.EndsWith(".", StringComparison.Ordinal) ||
                Uri.CheckHostName(name) != UriHostNameType.Dns || IPAddress.TryParse(name, out _))
                throw new InputException("Use a fully qualified DNS name.");
            if (managementHost != null && !TenantDomain(name)) throw new InputException("Management domains are reserved.");
            return name;
        }

        private object WebsiteCommand(string actor, JsonElement body, string action, bool admin)
        {
            bool CanManage(Site s) => admin || Same(actor, s.Owner);
            var owned = data.Sites.Where(CanManage);
            switch (action)
            {
                case "sites":
                    return new
                    {
                        user = actor, localSession = true,
                        rows = owned.Select(s => new { site = s.Id, owner = s.Owner, prefix = s.Prefix, enabled = s.Enabled,
                            domains = s.Domains.Count(d => d.Verified), pending = s.Domains.Count(d => !d.Verified) }).ToArray(),
                        actions = admin ? new[] { "sites.create", "sites.start", "sites.stop" } : new[] { "sites.create" }
                    };
                case "domains":
                    return new
                    {
                        rows = owned.SelectMany(s => s.Domains.Select(d => new { site = s.Id, domain = d.Name, verified = d.Verified,
                            txtName = "_socketjack." + d.Name, txtValue = d.Verified ? "" : d.Challenge })).ToArray(),
                        actions = new[] { "domains.add", "domains.verify", "domains.remove" }
                    };
                case "source":
                case "deployments":
                case "errors":
                case "source.read":
                case "source.commit":
                case "rollback":
                    return StaticCommand(actor, body, action);
            }

            var site = Text(body, "site", 63).ToLowerInvariant();
            if (site.Any(c => !(c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '-')) ||
                site.StartsWith("-", StringComparison.Ordinal) || site.EndsWith("-", StringComparison.Ordinal))
                throw new InputException("Choose a site ID with letters, digits and internal hyphens.");
            if (action == "sites.create")
            {
                if (data.Sites.Any(s => Same(s.Id, site))) throw new InputException("Choose a different site ID.");
                var prefix = body.TryGetProperty("prefix", out _) ? Text(body, "prefix", 64) : "/";
                if (prefix[0] != '/' || prefix.Skip(1).Any(c => !char.IsLetterOrDigit(c) && c != '-') ||
                    new[] { "/admin", "/account", "/api", "/sql" }.Contains(prefix, StringComparer.OrdinalIgnoreCase))
                    throw new InputException("Choose a single, unreserved path segment beginning with /.");
                try { ReleaseBranch.ValidatePath(site); }
                catch (ArgumentException) { throw new InputException("Choose a different site ID."); }
                if (body.TryGetProperty("branch", out _) && Text(body, "branch", 63) != StaticBranch)
                    throw new InputException("Static websites use the main branch.");
                var candidate = new Site { Id = site, Owner = actor, Prefix = prefix };
                if (body.TryGetProperty("domain", out var initial) && initial.ValueKind == JsonValueKind.String && initial.GetString() != "")
                    candidate.Domains.Add(new Domain { Name = DomainName(body), Challenge = RandomId() });
                Change(actor, action, site, next => next.Sites.Add(candidate));
                return new { message = "Site created in a stopped state. Verify its domain before activation." };
            }

            var selected = owned.FirstOrDefault(s => s.Id == site) ?? throw new UnauthorizedAccessException();
            if (action == "sites.start" || action == "sites.stop")
            {
                if (!admin) throw new UnauthorizedAccessException();
                if (action == "sites.start" && !selected.Domains.Any(d => d.Verified))
                    throw new InputException("Verify a domain first.");
                Change(actor, action, site, next => next.Sites.Single(s => s.Id == site).Enabled = action == "sites.start");
                return new { message = "Website state updated." };
            }
            if (action != "domains.add" && action != "domains.verify" && action != "domains.remove")
                throw new InputException("This host has no release provider.");
            string domain = DomainName(body);
            if (action == "domains.verify")
            {
                var claim = selected.Domains.FirstOrDefault(d => d.Name == domain) ?? throw new InputException();
                if (!claim.Verified && VerifyTxt?.Invoke("_socketjack." + domain, claim.Challenge) != true)
                    throw new InputException("The required TXT record has not been verified.");
            }
            Change(actor, action, site + "/" + domain, next =>
            {
                var entry = next.Sites.Single(s => s.Id == site);
                var claim = entry.Domains.FirstOrDefault(d => d.Name == domain);
                if (action == "domains.add")
                {
                    if (claim != null) throw new InputException("This site already has this domain.");
                    entry.Domains.Add(new Domain { Name = domain, Challenge = RandomId() });
                }
                else if (claim == null) throw new InputException();
                else if (action == "domains.remove") entry.Domains.Remove(claim);
                else
                {
                    // Pending claims never reserve routing rights for a domain.
                    if (next.Sites.Any(s => s.Id != site && s.Domains.Any(d => d.Verified && d.Name == domain)))
                        throw new InputException("This domain is already in use.");
                    claim.Verified = true;
                }
                if (!entry.Domains.Any(d => d.Verified)) entry.Enabled = false;
            });
            return new { message = "Domain settings saved." };
        }

        private sealed class Ticket
        {
            public string Id { get; set; } = Guid.NewGuid().ToString("N");
            public string Title { get; set; } = "";
            public string Owner { get; set; } = "";
            public string Status { get; set; } = "Open";
            public string Priority { get; set; } = "Normal";
            public bool Archived { get; set; }
            public List<Reply> Messages { get; set; } = new List<Reply>();
        }

        private sealed class Reply
        {
            public DateTimeOffset Sent { get; set; } = DateTimeOffset.UtcNow;
            public string Author { get; set; } = "";
            public string Text { get; set; } = "";
            public string FileName { get; set; } = "";
            public string File { get; set; } = "";
        }

        private static Reply Message(string actor, JsonElement body)
        {
            var reply = new Reply { Author = actor, Text = Text(body, "message", 10000) };
            if (body.TryGetProperty("file", out _))
            {
                var file = Convert.FromBase64String(Text(body, "file", 350000));
                var name = Text(body, "fileName", 96);
                if (file.Length == 0 || file.Length > 256 * 1024 || name.Any(c => !char.IsLetterOrDigit(c) && " ._-".IndexOf(c) < 0)
                    || !new[] { ".txt", ".log", ".png", ".jpg", ".pdf" }.Contains(System.IO.Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
                    throw new InputException("Attach one text, log, PNG, JPEG or PDF file up to 256 KiB.");
                reply.FileName = name;
                reply.File = Convert.ToBase64String(file);
            }
            return reply;
        }

        private object TicketCommand(string actor, JsonElement body, string action, bool admin)
        {
            var visible = data.Tickets.Where(t => admin || Same(actor, t.Owner));
            if (action == "tickets")
                return new
                {
                    rows = visible.OrderByDescending(t => t.Messages.Last().Sent).Select(t => new
                    {
                        id = t.Id, title = t.Title, owner = t.Owner, status = t.Status, priority = t.Priority,
                        archived = t.Archived, replies = t.Messages.Count - 1, updated = t.Messages.Last().Sent
                    }).ToArray(),
                    actions = admin ? new[] { "tickets.create", "tickets.read", "tickets.reply", "tickets.update" } :
                        new[] { "tickets.create", "tickets.read", "tickets.reply" }
                };
            if (action == "tickets.create")
            {
                var ticket = new Ticket { Owner = actor, Title = Text(body, "title", 180) };
                ticket.Messages.Add(Message(actor, body));
                Change(actor, action, ticket.Id, next => next.Tickets.Add(ticket));
                return new { message = "Ticket created.", id = ticket.Id };
            }
            var id = Text(body, "id", 64);
            var current = visible.FirstOrDefault(t => Same(t.Id, id)) ?? throw new UnauthorizedAccessException();
            if (action == "tickets.read")
                return new { title = current.Title, rows = current.Messages.Select(m => new
                { time = m.Sent, author = m.Author, message = m.Text, fileName = m.FileName, file = m.File }).ToArray() };
            Change(actor, action, id, next =>
            {
                var target = next.Tickets.Single(t => t.Id == current.Id);
                if (action == "tickets.reply")
                {
                    if (target.Archived) throw new InputException("Restore the archived ticket first.");
                    target.Messages.Add(Message(actor, body));
                    target.Status = admin ? "Waiting for user" : "Open";
                }
                else if (action == "tickets.update" && admin)
                {
                    target.Status = Text(body, "status", 32);
                    target.Priority = Text(body, "priority", 16);
                    target.Archived = Flag(body, "archived");
                    if (!new[] { "Open", "In progress", "Waiting for user", "Resolved" }.Contains(target.Status) ||
                        !new[] { "Low", "Normal", "High", "Critical" }.Contains(target.Priority)) throw new InputException();
                }
                else throw new UnauthorizedAccessException();
            });
            return new { message = "Ticket updated." };
        }
    }
}
