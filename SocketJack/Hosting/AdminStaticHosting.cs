#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using SocketJack.Diagnostics;
using SocketJack.Net;

namespace SocketJack.Hosting
{
    public sealed partial class AdminPanel
    {
        private const string StaticBranch = "main";
        private string? managementHost;
        private readonly Dictionary<string, SourceRevision> activeFiles = new Dictionary<string, SourceRevision>();
        private static readonly UTF8Encoding StrictText = new UTF8Encoding(false, true);

        private sealed class StaticRelease
        {
            public long Revision { get; set; }
            public string Digest { get; set; } = "";
            public string Id { get; set; } = "";
        }

        private bool TenantDomain(string name) => managementHost != null && !Same(name, managementHost);

        /// <summary>
        /// Optional handler for unmatched GET and HEAD requests on a trusted HTTPS listener. Pass
        /// the host-validated request after reserving management routes. A false result leaves the
        /// response untouched. Missing files inside an active tenant mount return a terminal 404.
        /// </summary>
        public bool TryServeStatic(HttpRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (request.Method != "GET" && request.Method != "HEAD") return false;
            if (string.IsNullOrWhiteSpace(request.Host) || request.Host.Length > 259 ||
                !Uri.TryCreate("https://" + request.Host, UriKind.Absolute, out var uri) ||
                uri.HostNameType != UriHostNameType.Dns || uri.UserInfo.Length != 0 ||
                !Same(uri.Authority, request.Host) || !uri.IsDefaultPort) return false;
            var domain = uri.IdnHost;
            string route = request.Path;
            if (string.IsNullOrEmpty(route) || route[0] != '/') return false;
            lock (gate)
            {
                if (HostingAction != null || !TenantDomain(domain)) return false;
                var site = data.Sites.FirstOrDefault(s => s.Enabled && s.Domains.Any(d => d.Verified && Same(d.Name, domain)) &&
                    (s.Prefix == "/" || Same(route, s.Prefix) || route.StartsWith(s.Prefix + "/", StringComparison.OrdinalIgnoreCase)));
                if (site == null) return false;
                string name = route.Substring(site.Prefix.Length);
                if (site.Prefix != "/" && name.StartsWith("/", StringComparison.Ordinal)) name = name.Substring(1);
                if (name == "" || name.EndsWith("/", StringComparison.Ordinal)) name += "index.html";
                var context = request.Context;
                var response = context.Response;
                response.Headers["Cache-Control"] = "private, no-store";
                response.Headers["Content-Security-Policy"] = "sandbox; default-src 'none'; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; form-action 'none'; base-uri 'none'";
                response.Headers["Referrer-Policy"] = "no-referrer";
                response.Headers["X-Content-Type-Options"] = "nosniff";
                response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
                string? mime = AssetType(name);
                byte[]? bytes = null;
                if (mime != null && site.Active != null)
                {
                    try
                    {
                        if (!activeFiles.TryGetValue(site.Id, out var snapshot) ||
                            snapshot.Revision != site.Active.Revision || snapshot.Digest != site.Active.Digest)
                        {
                            snapshot = CheckRelease(Branch(site), site.Active);
                            activeFiles[site.Id] = snapshot;
                        }
                        snapshot.Files.TryGetValue(name, out bytes);
                    }
                    catch (Exception ex) when (ex is IOException || ex is InvalidDataException ||
                        ex is JsonException || ex is ArgumentException || ex is UnauthorizedAccessException)
                    {
                        context.StatusCode = "503 Service Unavailable";
                        response.BodyBytes = Array.Empty<byte>();
                        return true;
                    }
                }
                if (bytes == null)
                {
                    context.StatusCode = "404 Not Found";
                    response.BodyBytes = Array.Empty<byte>();
                    return true;
                }
                context.StatusCode = "200 OK";
                context.ContentType = mime!;
                response.ContentType = context.ContentType;
                response.BodyBytes = request.Method == "HEAD" ? Array.Empty<byte>() : (byte[])bytes.Clone();
                return true;
            }
        }

        private static string? AssetType(string name)
        {
            // Only portable, unencoded public URL names. No OS path is constructed from an asset name.
            if (name.Length < 1 || name.Length > 180 || name.Any(c => !(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z'
                || c >= '0' && c <= '9' || c == '.' || c == '-' || c == '_' || c == '/'))) return null;
            var parts = name.Split('/');
            if (parts.Any(p => p.Length == 0 || p[0] == '.' || p.EndsWith(".", StringComparison.Ordinal)) ||
                new[] { "admin", "api", "account", "sql", "bin", "obj" }.Contains(parts[0], StringComparer.OrdinalIgnoreCase)) return null;
            try { ReleaseBranch.ValidatePath(name); }
            catch (ArgumentException) { return null; }
            switch (Path.GetExtension(name).ToLowerInvariant())
            {
                case ".html": return "text/html";
                case ".css": return "text/css";
                case ".txt": return "text/plain";
                default: return null;
            }
        }

        private ReleaseBranch Branch(Site site)
        {
            string root = Path.Combine(Path.GetDirectoryName(path)!, "published-sites");
            // This is a private store. The only path components controlled by the host are approved site IDs
            // and the fixed release branch. User-selected URL paths remain keys inside immutable snapshots.
            foreach (var directory in new[] { root, Path.Combine(root, site.Id), Path.Combine(root, site.Id, StaticBranch) })
            {
                if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Linked release directories are not allowed.");
            }
            return new ReleaseBranch(root, site.Id, StaticBranch, IsPublisher);
        }

        private bool IsPublisher(string actor) => data.Users.Any(u => u.Enabled && u.Admin && Same(u.Id, actor));

        private static BuildCandidate ValidateStatic(SourceRevision source)
        {
            BuildCandidate Failure(string code, string file, string reason) => new BuildCandidate
            {
                Diagnostics = new[] { new BuildDiagnostic { Code = code, Path = file, Message = reason } }
            };
            if (!source.Files.TryGetValue("index.html", out var index) || string.IsNullOrWhiteSpace(StrictText.GetString(index)))
                return Failure("SJS001", "index.html", "Add a nonempty index.html to the site.");
            if (source.Files.Count > 256 || source.Files.Values.Sum(f => f.LongLength) > 4194304)
                return Failure("SJS002", "", "A static site may contain up to 256 files and 4 MiB.");
            foreach (var item in source.Files)
            {
                if (AssetType(item.Key) == null || item.Value.Length > 512 * 1024)
                    return Failure("SJS003", item.Key, "Choose a public HTML, CSS or text file up to 512 KiB.");
                string text = StrictText.GetString(item.Value);
                if (text.IndexOf('\0') >= 0 || (AssetType(item.Key) == "text/html" &&
                    (text.IndexOf("<script", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    text.Contains("<%") || text.Contains("<?"))))
                    return Failure("SJS004", item.Key, "Use static content without scripts, server directives or binary data.");
            }
            return new BuildCandidate { Compiled = true, TestsPassed = true, ReleaseId = Guid.NewGuid().ToString("N") };
        }

        private static SourceRevision CheckRelease(ReleaseBranch branch, StaticRelease release)
        {
            var source = branch.Read(release.Revision);
            var status = branch.Status(release.Revision);
            if (status.State != "active" || status.ReleaseId != release.Id || source.Digest != release.Digest ||
                !ValidateStatic(source).TestsPassed) throw new InvalidDataException("The approved site snapshot is unavailable.");
            return source;
        }

        private sealed class StaticPublisher : IPublishingAuthority
        {
            private readonly AdminPanel panel;
            private readonly SourceRevision expected;
            private readonly string id;
            internal StaticPublisher(AdminPanel panel, SourceRevision expected, string site)
            {
                this.panel = panel;
                this.expected = expected;
                id = site;
            }

            public bool TryActivate(string site, string branch, long revision, string digest, string releaseId, string administrator)
            {
                if (site != id || branch != StaticBranch || revision != expected.Revision || digest != expected.Digest ||
                    administrator != expected.Actor || !panel.IsPublisher(administrator)) return false;
                panel.Change(administrator, "source.activate", id + "/" + releaseId, next =>
                {
                    var current = next.Sites.Single(s => s.Id == id);
                    current.Previous = current.Active;
                    current.Active = new StaticRelease { Revision = revision, Digest = digest, Id = releaseId };
                });
                panel.activeFiles.Remove(id);
                return true;
            }
        }

        private object StaticCommand(string actor, JsonElement body, string action)
        {
            if (!IsPublisher(actor)) throw new UnauthorizedAccessException();
            if (body.TryGetProperty("branch", out _) && Text(body, "branch", 63) != StaticBranch)
                throw new InputException("Use the approved main branch.");
            var selected = body.TryGetProperty("site", out _) ? Text(body, "site", 63) : null;
            var sites = data.Sites.Where(s => selected == null || Same(s.Id, selected)).ToArray();
            if (action == "source")
            {
                var rows = sites.SelectMany(site =>
                {
                    var head = Branch(site).Read();
                    return head.Files.Select(f => new { site = site.Id, branch = StaticBranch, revision = head.Revision,
                        path = f.Key, bytes = f.Value.Length, actor = head.Actor, message = head.Message });
                }).ToArray();
                return new { rows, actions = new[] { "source.read", "source.commit" },
                    message = "Use the main branch. Start with index.html, then add static HTML, CSS and text files." };
            }
            if (action == "deployments")
                return new
                {
                    actions = new[] { "rollback" },
                    rows = sites.Select(site =>
                    {
                        var report = Branch(site).Status();
                        return new { site = site.Id, branch = StaticBranch, revision = report.Revision, state = report.State,
                            liveRevision = site.Active?.Revision, releaseId = site.Active?.Id, previous = site.Previous?.Id, enabled = site.Enabled };
                    }).ToArray()
                };
            if (action == "errors")
                return new
                {
                    rows = sites.SelectMany(site =>
                    {
                        var branch = Branch(site);
                        return Enumerable.Range(0, (int)Math.Min(25, branch.Head)).SelectMany(offset =>
                        {
                            var report = branch.Status(branch.Head - offset);
                            return report.Diagnostics.Select(d => new { site = site.Id, revision = report.Revision,
                                severity = d.Severity, path = d.Path, code = d.Code, message = d.Message });
                        });
                    }).Take(500).ToArray()
                };
            if (selected == null || sites.Length != 1) throw new InputException("Select an existing site.");
            var target = sites[0];
            var repository = Branch(target);
            if (action == "rollback")
            {
                if (target.Active == null || target.Previous == null || target.Active.Id != Text(body, "releaseId", 64))
                    throw new InputException("The active release changed or no previous release is available.");
                CheckRelease(repository, target.Previous);
                Change(actor, action, target.Id + "/" + target.Previous.Id, next =>
                {
                    var site = next.Sites.Single(s => s.Id == target.Id);
                    (site.Active, site.Previous) = (site.Previous, site.Active);
                });
                activeFiles.Remove(target.Id);
                return new { message = "Restored the previous release. Source history is unchanged." };
            }
            if (Text(body, "branch", 63) != StaticBranch || !body.TryGetProperty("revision", out var field) ||
                field.ValueKind != JsonValueKind.Number || !field.TryGetInt64(out var revision) || revision != repository.Head)
                throw new InputException("The source changed. Refresh and compare before committing.");
            string name = Text(body, "path", 180);
            if (AssetType(name) == null) throw new InputException("Use a public, relative HTML, CSS or text path.");
            var source = repository.Read();
            if (action == "source.read")
            {
                if (!source.Files.TryGetValue(name, out var file)) throw new InputException("File unavailable.");
                return new { revision, content = StrictText.GetString(file) };
            }
            if (action != "source.commit" || !body.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
                throw new InputException();
            var bytes = StrictText.GetBytes(content.GetString()!);
            if (bytes.Length > 512 * 1024) throw new InputException("Static files are limited to 512 KiB.");
            if (!source.Files.ContainsKey(name) && source.Files.Keys.Any(k => Same(k, name)))
                throw new InputException("Match the existing filename exactly.");
            source.Files[name] = bytes;
            if (source.Files.Count > 256 || source.Files.Values.Sum(v => v.LongLength) > 4194304)
                throw new InputException("A static site may contain up to 256 files and 4 MiB.");
            long number;
            try { number = repository.Commit(actor, revision, Text(body, "message", 160), source.Files); }
            catch (ArgumentException) { throw new InputException("Check the path and commit message."); }
            var updated = repository.Read(number);
            if (number == revision && updated.Actor != actor)
                return new { revision, message = "No content change. The current release is unchanged." };
            var result = repository.BuildAsync(number, (s, _) => Task.FromResult(ValidateStatic(s)),
                new StaticPublisher(this, updated, target.Id)).GetAwaiter().GetResult();
            if (result.State != "active")
                return new { revision = number, message = "Revision saved. Validation failed. See Error reports for details." };
            return new { revision = number, message = number == revision ? "No content change." : "The checked release is now selected." };
        }
    }
}
