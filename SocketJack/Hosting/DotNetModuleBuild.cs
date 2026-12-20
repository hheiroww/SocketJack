#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Win32.SafeHandles;
using SocketJack.Diagnostics;

namespace SocketJack.Hosting;

/// <summary>
/// Restores, builds and tests an approved .NET worker project in a dedicated Windows account.
/// The host must provision a protected SDK and a private fixed-drive build root. Grant the
/// build identity inherited modify rights on child directories only, never the parent, published
/// files, service policy or application data. Use a dedicated account per trust boundary and
/// restrict network access to approved package feeds. Every run gets a new workspace.
/// </summary>
public sealed class DotNetModuleBuild
{
    private readonly WindowsModuleLauncher launcher;
    private readonly string dotnet;
    private readonly string root;
    private readonly string project;
    private readonly string tests;
    private readonly string entry;
    private readonly SemaphoreSlim gate = new SemaphoreSlim(1);
    private const int MaxDiagnostics = 200;
    private const int MaxFiles = 4096;
    private const int MaxBytes = 128 * 1024 * 1024;

    /// <summary>Paths within the source tree use forward slashes. The test project must
    /// produce at least one passing VSTest result. No arguments are accepted from source metadata.</summary>
    public DotNetModuleBuild(WindowsModuleLauncher launcher, string dotnetPath, string buildRoot,
        string projectPath, string testsPath, string entryDll)
    {
        this.launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        project = Project(projectPath);
        tests = Project(testsPath);
        if (string.Equals(project, tests, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("A separate test project is required.");
        ReleaseBranch.ValidatePath(entryDll);
        if (entryDll.IndexOf('/') >= 0 || !entryDll.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            || entryDll.Length <= 4) throw new ArgumentException("A .dll filename is required.", nameof(entryDll));
        entry = entryDll;
        dotnet = Local(dotnetPath);
        root = Local(buildRoot).TrimEnd('\\');
        if (root.Length < 4 || !Path.GetFileName(dotnet).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)
            || dotnet.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The protected SDK must be separate from the build directory.");
    }

    private static string Local(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value) || value.Length < 4 ||
            value[1] != ':' || value[2] != '\\' || value.IndexOf(':', 2) >= 0 ||
            new DriveInfo(value.Substring(0, 3)).DriveType != DriveType.Fixed)
            throw new ArgumentException("Use an absolute path on a fixed Windows drive.");
        return Path.GetFullPath(value);
    }

    private static string Project(string path)
    {
        ReleaseBranch.ValidatePath(path);
        if (!path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only C# and Visual Basic project paths are supported.");
        return path;
    }

    /// <summary>
    /// Calls the trusted stage operation only with an in-memory snapshot after a successful build and
    /// passing test run. The receiver must store immutable bytes, authorize activation separately and
    /// never let a worker-provided path select a destination outside its own release.
    /// </summary>
    public async Task<BuildCandidate> BuildAsync(SourceRevision source,
        Func<string, IReadOnlyDictionary<string, byte[]>, Task> stage, CancellationToken token = default)
    {
        if (source == null || stage == null) throw new ArgumentNullException(source == null ? nameof(source) : nameof(stage));
        var messages = new Diagnostics();
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(10));
            var ct = deadline.Token;
            if (!HasLocks(source.Files))
                return messages.Fail("SJ1001", "Each selected project and its packages.lock.json must be present in the revision.");
            ValidateParents(root);
            ValidateParents(dotnet);
            var release = Guid.NewGuid().ToString("N");
            var run = Path.Combine(root, release);
            if (!CreateDirectoryW(run, IntPtr.Zero)) throw new IOException("Could not reserve a fresh workspace.");
            using var pinned = Open(run, true);
            string tree = Directory.CreateDirectory(Path.Combine(run, "source")).FullName;
            string output = Directory.CreateDirectory(Path.Combine(run, "output")).FullName;
            string results = Directory.CreateDirectory(Path.Combine(run, "results")).FullName;
            string scratch = Directory.CreateDirectory(Path.Combine(run, "temp")).FullName;
            WriteSnapshot(source.Files, tree, ct);
            string app = Path.Combine(tree, project);
            string suite = Path.Combine(tree, tests);

            async Task<bool> Execute(string step, params string[] args)
            {
                ct.ThrowIfCancellationRequested();
                var spec = new ModuleProcessSpec(dotnet, tree, args);
                foreach (var key in new[] { "TEMP", "TMP", "USERPROFILE", "DOTNET_CLI_HOME", "HOME" }) spec.Environment[key] = scratch;
                spec.Environment["NUGET_PACKAGES"] = Path.Combine(scratch, "packages");
                spec.Environment["NUGET_HTTP_CACHE_PATH"] = Path.Combine(scratch, "cache");
                spec.Environment["APPDATA"] = Path.Combine(scratch, "roaming");
                spec.Environment["LOCALAPPDATA"] = Path.Combine(scratch, "local");
                spec.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(dotnet)!;
                spec.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
                spec.Environment["DOTNET_NOLOGO"] = "1";
                spec.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US";
                spec.Environment["VSLANG"] = "1033";
                spec.Environment["MSBUILDDISABLENODEREUSE"] = "1";
                using var process = launcher.Start(spec);
                process.ToWorker.Dispose();
                var stdout = Task.Run(() => messages.Drain(process.FromWorker, tree));
                var stderr = Task.Run(() => messages.Drain(process.StandardError, tree));
                try
                {
                    var exit = await process.WaitForExitAsync(ct).ConfigureAwait(false);
                    var drain = Task.WhenAll(stdout, stderr);
                    if (await Task.WhenAny(drain, Task.Delay(TimeSpan.FromSeconds(10), ct)).ConfigureAwait(false) != drain)
                        throw new IOException("Worker output failed to close.");
                    await drain.ConfigureAwait(false);
                    if (exit == 0 && !messages.Failed) return true;
                    messages.Error("SJ1002", step + " failed.");
                    return false;
                }
                finally
                {
                    process.Dispose();
                    try { await Task.WhenAll(stdout, stderr).ConfigureAwait(false); }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                }
            }

            if (!await Execute("Application restore", "restore", app, "--locked-mode", "-p:Configuration=Release").ConfigureAwait(false)
                || !await Execute("Test restore", "restore", suite, "--locked-mode", "-p:Configuration=Release").ConfigureAwait(false)
                || !await Execute("Build", "build", app, "--no-restore", "-c", "Release",
                    "-p:Deterministic=true", "-p:UseSharedCompilation=false", "-p:BuildPackage=false").ConfigureAwait(false)
                || !await Execute("Tests", "test", suite, "--no-restore", "-c", "Release", "--results-directory", results,
                    "--logger", "trx;LogFilePrefix=checks", "-p:UseSharedCompilation=false", "-p:BuildPackage=false").ConfigureAwait(false))
                return messages.Result();
            ct.ThrowIfCancellationRequested();
            if (!TestsPassed(results)) return messages.Fail("SJ1003", "Test results are absent, incomplete or unsuccessful.");
            if (!await Execute("Publish", "publish", app, "-c", "Release", "--no-restore", "--no-self-contained",
                "--output", output, "-p:UseAppHost=false", "-p:Deterministic=true", "-p:UseSharedCompilation=false",
                "-p:DebugType=None", "-p:DebugSymbols=false", "-p:BuildPackage=false").ConfigureAwait(false))
                return messages.Result();

            var files = Snapshot(output, ct);
            if (!files.TryGetValue(entry, out var assembly) || assembly.Length < 2 || assembly[0] != 'M' || assembly[1] != 'Z')
                return messages.Fail("SJ1004", "The expected module assembly was missing or invalid.");
            ct.ThrowIfCancellationRequested();
            await stage(release, files).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return messages.Result(release);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return messages.Fail("SJ1005", "The build exceeded its deadline."); }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return messages.Fail("SJ1006", "Build isolation, validation or staging failed. Check the host's build policy.");
        }
        finally { gate.Release(); }
    }

    private bool HasLocks(Dictionary<string, byte[]> files)
    {
        if (files.Count == 0 || files.Count > MaxFiles) return false;
        foreach (string name in new[] { project, tests })
        {
            string lockName = name.Substring(0, name.LastIndexOf('/') + 1) + "packages.lock.json";
            if (!files.ContainsKey(name) || !files.ContainsKey(lockName)) return false;
        }
        return true;
    }

    private static void WriteSnapshot(Dictionary<string, byte[]> files, string tree, CancellationToken ct)
    {
        long bytes = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            ReleaseBranch.ValidatePath(file.Key);
            if ((bytes += file.Value.Length) > 32 * 1024 * 1024) throw new InvalidDataException();
            var path = Path.GetFullPath(Path.Combine(tree, file.Key));
            if (!path.StartsWith(tree + "\\", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(file.Value, 0, file.Value.Length);
        }
    }

    internal static bool TestsPassed(string directory)
    {
        using var pin = Open(directory, true);
        bool found = false;
        int count = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*.trx"))
        {
            if (++count > 64) return false;
            using var handle = Open(file, false);
            using var input = new FileStream(handle, FileAccess.Read);
            if (input.Length > 8 * 1024 * 1024) return false;
            using var xml = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 8 * 1024 * 1024
            });
            bool passed = false, counters = false;
            while (xml.Read())
            {
                if (xml.NodeType != XmlNodeType.Element) continue;
                if (xml.LocalName == "ResultSummary")
                {
                    if (passed || (xml.GetAttribute("outcome") != "Completed" && xml.GetAttribute("outcome") != "Passed")) return false;
                    passed = true;
                }
                if (xml.LocalName == "Counters")
                {
                    if (counters || !int.TryParse(xml.GetAttribute("passed"), out var n) || n < 1 ||
                        !int.TryParse(xml.GetAttribute("total"), out var total) || total != n ||
                        !int.TryParse(xml.GetAttribute("executed"), out var executed) || executed != n ||
                        xml.GetAttribute("failed") != "0" || xml.GetAttribute("error") != "0") return false;
                    counters = true;
                }
            }
            if (!passed || !counters) return false;
            found = true;
        }
        return found;
    }

    internal static Dictionary<string, byte[]> Snapshot(string output, CancellationToken ct)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        int remaining = MaxBytes, count = 0;
        void Read(string directory, int depth)
        {
            if (depth > 32) throw new InvalidDataException();
            using var pin = Open(directory, true);
            foreach (string path in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                if (++count > MaxFiles) throw new InvalidDataException();
                string name = path.Substring(output.Length + 1).Replace('\\', '/');
                ReleaseBranch.ValidatePath(name);
                if ((File.GetAttributes(path) & FileAttributes.Directory) != 0) { Read(path, depth + 1); continue; }
                using var handle = Open(path, false);
                using var input = new FileStream(handle, FileAccess.Read);
                if (input.Length > remaining) throw new InvalidDataException();
                var bytes = new byte[checked((int)input.Length)];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    var n = input.Read(bytes, offset, bytes.Length - offset);
                    if (n == 0) throw new EndOfStreamException();
                    offset += n;
                }
                files.Add(name, bytes);
                remaining -= bytes.Length;
            }
        }
        Read(output, 0);
        return files;
    }

    private static void ValidateParents(string path)
    {
        for (string? directory = path; directory != null; directory = Path.GetDirectoryName(directory))
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Reparse points are not permitted in build policy.");
    }

    // Pin the entire directory chain during enumeration. Open the link itself, check identity and
    // link count, and read only via that same handle. A junction is never followed into another tree.
    private static SafeFileHandle Open(string path, bool directory)
    {
        var file = CreateFileW(path, directory ? 0x80u : 0x80000000u, 1, IntPtr.Zero, 3,
            0x00200000u | (directory ? 0x02000000u : 0), IntPtr.Zero);
        try
        {
            var full = new StringBuilder(32768);
            if (file.IsInvalid || !GetFileInformationByHandle(file, out var info) ||
                (info.Attributes & 0x400) != 0 || ((info.Attributes & 0x10) != 0) != directory ||
                (!directory && info.Links != 1) ||
                GetFinalPathNameByHandleW(file, full, (uint)full.Capacity, 0) == 0 ||
                !string.Equals(full.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid build output.");
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Info
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        internal uint Serial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);
    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing, IntPtr security,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out Info info);

    // Stdout and stderr can contain arbitrary customer content, terminal controls, paths and secrets.
    // Keep only a recognized code, a location within this revision and a host-authored explanation.
    internal sealed class Diagnostics
    {
        private readonly List<BuildDiagnostic> records = new List<BuildDiagnostic>();
        internal bool Failed { get; private set; }
        private static readonly Regex Diagnostic = new Regex(
            @"\b(?<severity>error|warning)\s+(?<code>[a-z]{1,12}\d{2,8})\s*:",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
        private static readonly Regex Location = new Regex(
            @"\((?<line>\d{1,8}),(?<col>\d{1,8})(?:,\d+,\d+)?\)\s*:\s*$",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

        internal void Drain(Stream stream, string tree)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, true, 4096, true);
            char[] buffer = new char[4096];
            var line = new StringBuilder();
            int n;
            while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                for (int i = 0; i < n; i++)
                {
                    if (buffer[i] == '\n' || buffer[i] == '\r')
                    {
                        if (line.Length > 0) Parse(line.ToString(), tree);
                        line.Clear();
                    }
                    else if (line.Length < 4096) line.Append(buffer[i]);
                }
            }
            if (line.Length > 0) Parse(line.ToString(), tree);
        }

        private void Parse(string text, string tree)
        {
            var match = Diagnostic.Match(text);
            if (!match.Success) return;
            string code = match.Groups["code"].Value.ToUpperInvariant();
            var item = new BuildDiagnostic
            {
                Severity = match.Groups["severity"].Value.ToLowerInvariant(),
                Code = code,
                Message = code switch
                {
                    "CS1002" => "Expected a semicolon.",
                    "CS1513" => "Expected a closing brace.",
                    "CS0103" => "An identifier is unavailable in this scope.",
                    "CS0246" => "A type or namespace could not be resolved.",
                    "CS0029" => "The assigned value has an incompatible type.",
                    "CS1061" => "The requested member could not be resolved.",
                    "BC30451" => "An identifier has not been declared.",
                    "BC30035" => "Syntax error.",
                    "NU1004" => "Package dependencies do not match the lock file.",
                    _ => "Review the SDK diagnostic for " + code + "."
                }
            };
            string before = text.Substring(0, match.Index);
            var location = Location.Match(before);
            if (location.Success)
            {
                int.TryParse(location.Groups["line"].Value, out int line);
                int.TryParse(location.Groups["col"].Value, out int column);
                item.Line = line;
                item.Column = column;
                var path = before.Substring(0, location.Index).Trim();
                if (path.StartsWith(tree + "\\", StringComparison.OrdinalIgnoreCase)) path = path.Substring(tree.Length + 1);
                path = path.Replace('\\', '/');
                try { ReleaseBranch.ValidatePath(path); item.Path = path; }
                catch (ArgumentException) { }
            }
            Add(item);
        }

        private void Add(BuildDiagnostic item)
        {
            lock (records)
            {
                if (item.Severity == "error") Failed = true;
                if (records.Count < MaxDiagnostics) records.Add(item);
                else if (item.Severity == "error" && records[MaxDiagnostics - 1].Severity != "error")
                    records[MaxDiagnostics - 1] = item;
            }
        }
        internal void Error(string code, string message) => Add(new BuildDiagnostic { Severity = "error", Code = code, Message = message });
        internal BuildCandidate Fail(string code, string message)
        {
            Error(code, message);
            return Result();
        }
        internal BuildCandidate Result(string release = "") => new BuildCandidate
        {
            Compiled = release != "" && !Failed, TestsPassed = release != "" && !Failed,
            Diagnostics = records.ToArray(), ReleaseId = release
        };
    }
}
