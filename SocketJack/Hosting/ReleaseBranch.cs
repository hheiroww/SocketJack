#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SocketJack.Diagnostics;
using SocketJack.VersionControl;

namespace SocketJack.Diagnostics {
    /// <summary>A bounded, client-safe diagnostic. Never use raw process output as a public report.</summary>
    public sealed class BuildDiagnostic {
        public string Severity { get; set; } = "error";
        public string Code { get; set; } = "";
        public string Message { get; set; } = "";
        public string Path { get; set; } = "";
        public int Line { get; set; }
        public int Column { get; set; }
    }

    public sealed class BuildReport {
        public long Revision { get; set; }
        public string State { get; set; } = "queued";
        public string ReleaseId { get; set; } = "";
        public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
        public BuildDiagnostic[] Diagnostics { get; set; } = Array.Empty<BuildDiagnostic>();
    }
}

namespace SocketJack.Hosting {
    public sealed class SourceRevision {
        public long Revision { get; set; }
        public long Parent { get; set; }
        public string Actor { get; set; } = "";
        public string Message { get; set; } = "";
        public string Digest { get; set; } = "";
        public DateTimeOffset CreatedUtc { get; set; }
        public Dictionary<string,byte[]> Files { get; set; } = new Dictionary<string,byte[]>();
    }

    /// <summary>Implementation runs outside the publisher. A candidate must pass every configured check.</summary>
    public sealed class BuildCandidate {
        public bool Compiled { get; set; }
        public bool TestsPassed { get; set; }
        public BuildDiagnostic[] Diagnostics { get; set; } = Array.Empty<BuildDiagnostic>();
        public string ReleaseId { get; set; } = "";
    }

    /// <summary>Only the trusted broker should implement this synchronous final compare-and-swap.
    /// Stage and probe before activation. Rejected changes must leave the previous release intact.</summary>
    public interface IPublishingAuthority {
        bool TryActivate(string site, string branch, long revision, string digest, string releaseId, string administrator);
    }

    /// <summary>Single writer per site/branch. The directory belongs to the host and must never be web-served.
    /// Commits are immutable snapshots. Build reports and the deployed version have separate lifetimes.</summary>
    public sealed class ReleaseBranch {
        private readonly string directory;
        private readonly object gate = new object();
        private readonly Func<string,bool> authorized;
        private readonly SemaphoreSlim builds = new SemaphoreSlim(1);
        private long head;
        public string Site { get; }
        public string Branch { get; }
        public long Head { get { lock (gate) return head; } }
        private static readonly Regex Identifier = new Regex(@"^[a-z0-9][a-z0-9_-]{0,62}\z",RegexOptions.CultureInvariant);
        private static readonly Regex Reserved = new Regex(@"^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³]|conin\$|conout\$)(\.|\z)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        public ReleaseBranch(string storage, string site, string branch, Func<string,bool> administrator) {
            if (!Identifier.IsMatch(site) || !Identifier.IsMatch(branch) || Reserved.IsMatch(site) || Reserved.IsMatch(branch))
                throw new ArgumentException("Invalid site or branch.");
            Site = site; Branch = branch;
            authorized = administrator ?? throw new ArgumentNullException(nameof(administrator));
            directory = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(storage),site,branch)).FullName;
            foreach (var path in Directory.EnumerateFiles(directory,"*.source")) {
                if (long.TryParse(Path.GetFileNameWithoutExtension(path), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                    head = Math.Max(head,n);
            }
            if (head != 0) Read(head);
        }

        public static void ValidatePath(string path) {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 240 || !path.IsNormalized() ||
                path.Any(c=>char.IsControl(c) || "<>:\"\\|?*".IndexOf(c)>=0)) throw new ArgumentException("Invalid source path.");
            foreach (var part in path.Split('/')) {
                if (part.Length==0 || part.Trim()!=part || part.EndsWith(".",StringComparison.Ordinal) ||
                    Reserved.IsMatch(part) || string.Equals(part,".git",StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Invalid source path segment.");
            }
        }

        private static string Hash(byte[] bytes) {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
        }

        private static string Fingerprint(IReadOnlyDictionary<string,byte[]> files) {
            var manifest = new StringBuilder();
            foreach (var pair in files.OrderBy(p=>p.Key,StringComparer.Ordinal))
                manifest.Append(Hash(pair.Value)).Append(' ').Append(pair.Key).Append('\n');
            return Hash(Encoding.UTF8.GetBytes(manifest.ToString()));
        }

        private static Dictionary<string,byte[]> Snapshot(IReadOnlyDictionary<string,byte[]> files) {
            if (files.Count == 0 || files.Count > 4096) throw new ArgumentException("Invalid source file count.");
            var snapshot = new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase);
            long size = 0;
            foreach (var pair in files) {
                ValidatePath(pair.Key);
                if (pair.Value == null || (size+=pair.Value.LongLength)>32L*1024*1024 || snapshot.ContainsKey(pair.Key))
                    throw new ArgumentException("Duplicate or oversized source.");
                snapshot.Add(pair.Key,(byte[])pair.Value.Clone());
            }
            return snapshot;
        }
        private string FileFor(long n,string suffix) => Path.Combine(directory,n.ToString(CultureInfo.InvariantCulture)+"."+suffix);

        private static void Persist(string destination, object data) {
            var temporary = destination + "." + Guid.NewGuid().ToString("N");
            using (var output = new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
                JsonSerializer.Serialize(output,data,data.GetType());
                output.Flush(true);
            }
            File.Move(temporary,destination);
        }

        /// <summary>Accept an authenticated administrator, never a name selected by the request body.</summary>
        public long Commit(string administrator,long expectedRevision,string message,IReadOnlyDictionary<string,byte[]> files) {
            if (!authorized(administrator)) throw new UnauthorizedAccessException();
            var snapshot = Snapshot(files);
            var description = RevisionControl.NormalizeDescription(message);
            string digest = Fingerprint(snapshot);
            lock (gate) {
                if (!authorized(administrator)) throw new UnauthorizedAccessException();
                if (!RevisionControl.CanCommit(expectedRevision,head)) throw new InvalidOperationException("Source changed. Pull and compare before committing.");
                if (head>0 && RevisionControl.SameContent(Read(head).Digest,digest)) return head;
                var next = new SourceRevision { Parent=head, Revision=checked(head+1), Actor=administrator, Message=description,
                    CreatedUtc=DateTimeOffset.UtcNow, Files=snapshot, Digest=digest };
                Persist(FileFor(next.Revision,"source"),next);
                return head = next.Revision;
            }
        }
        public SourceRevision Read(long? revision=null) {
            lock(gate) {
                long n=revision??head;
                if (n==0 && head==0) return new SourceRevision();
                if (n<1 || n>head) throw new ArgumentOutOfRangeException(nameof(revision));
                var snapshot=JsonSerializer.Deserialize<SourceRevision>(File.ReadAllBytes(FileFor(n,"source")));
                if (snapshot==null || snapshot.Revision!=n || snapshot.Parent!=n-1 ||
                    !RevisionControl.SameContent(snapshot.Digest,Fingerprint(Snapshot(snapshot.Files))))
                    throw new InvalidDataException("Invalid source snapshot.");
                return snapshot;
            }
        }
        public BuildReport Status(long? revision=null) {
            lock(gate) {
                var n=revision??head;
                if(n<0 || n>head) throw new ArgumentOutOfRangeException(nameof(revision));
                if (n==0) return new BuildReport { State="empty" };
                foreach (var state in new[]{"active","superseded","failed","building"}) {
                    var path=FileFor(n,state);
                    if (File.Exists(path)) return JsonSerializer.Deserialize<BuildReport>(File.ReadAllBytes(path)) ?? throw new InvalidDataException();
                }
                return new BuildReport { Revision=n,State=n<head?"superseded":"queued" };
            }
        }
        /// <summary>Serializes builds, while allowing new commits to supersede a running build.</summary>
        public async Task<BuildReport> BuildAsync(long revision,Func<SourceRevision,CancellationToken,Task<BuildCandidate>> build,
            IPublishingAuthority authority,CancellationToken token=default) {
            await builds.WaitAsync(token).ConfigureAwait(false);
            try {
                var source = Read(revision);
                var actor=source.Actor;
                var digest=source.Digest;
                lock (gate) {
                    var current=Status(revision);
                    if(current.State!="queued" && current.State!="building") return current;
                    if (current.State=="queued") Persist(FileFor(revision,"building"),new BuildReport{Revision=revision,State="building"});
                }
                var result=new BuildReport {Revision=revision,State="failed"};
                try {
                    if(!authorized(actor)) throw new UnauthorizedAccessException();
                    var candidate=await build(source,token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    result.Diagnostics=candidate.Diagnostics.Take(500).ToArray();
                    if (candidate.Compiled && candidate.TestsPassed && !string.IsNullOrWhiteSpace(candidate.ReleaseId) &&
                        candidate.Diagnostics.All(d=>d.Severity=="warning" || d.Severity=="info")) {
                        lock (gate) {
                            if(head!=revision) result.State="superseded";
                            else if(authorized(actor) && RevisionControl.SameContent(Read(revision).Digest,digest) &&
                                authority.TryActivate(Site,Branch,revision,digest,candidate.ReleaseId,actor)) {
                                result.State="active";
                                result.ReleaseId=candidate.ReleaseId;
                            }
                        }
                    }
                } catch (Exception e) when (e is not OutOfMemoryException) {
                    result.Diagnostics=new[]{new BuildDiagnostic{Code="SJ1001",Message=e is UnauthorizedAccessException ?
                        "Administrator authorization expired." : "The isolated build or activation failed. See the restricted service log."}};
                }
                if(result.State=="failed" && !result.Diagnostics.Any(d=>d.Severity=="error"))
                    result.Diagnostics = result.Diagnostics.Append(new BuildDiagnostic{Code="SJ1002",Message="A required build, test, readiness or publishing check failed."}).ToArray();
                result.UpdatedUtc=DateTimeOffset.UtcNow;
                lock(gate) Persist(FileFor(revision,result.State),result);
                return result;
            } finally { builds.Release(); }
        }
    }
}
