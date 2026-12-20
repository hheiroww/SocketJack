#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace SocketJack.Hosting;

/// <summary>Trusted, resolved process configuration. Resolve these values from a verified release
/// and administrator-owned policy. Never use client-submitted paths, commands or environment settings.</summary>
public sealed class ModuleProcessSpec
{
    public ModuleProcessSpec(string executable, string workingDirectory, params string[] arguments)
    {
        Executable = executable;
        WorkingDirectory = workingDirectory;
        Arguments = Array.AsReadOnly((string[])arguments.Clone());
    }
    public string Executable { get; }
    public string WorkingDirectory { get; }
    public IReadOnlyList<string> Arguments { get; }
    /// <summary>Explicit additions to the minimal process environment. Assign private TEMP and TMP directories here.</summary>
    public IDictionary<string, string> Environment { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Starts an isolated worker under an explicitly provisioned Windows user.
/// A trusted service must provide a fresh primary token for each launch. The launcher takes ownership
/// of that token. Provision a different account for each site and another for builds. Set NTFS permissions
/// and network policy separately. No fallback to the host account is attempted on failure.</summary>
public sealed class WindowsModuleLauncher : IModuleWorkerLauncher
{
    private readonly string accountSid;
    private readonly Func<SafeHandle> acquirePrimaryToken;
    private readonly Func<ModuleRelease, ModuleProcessSpec> resolve;

    public WindowsModuleLauncher(string accountSid, Func<SafeHandle> acquirePrimaryToken, Func<ModuleRelease, ModuleProcessSpec> resolve)
    {
        if (string.IsNullOrEmpty(accountSid) || !accountSid.StartsWith("S-1-5-21-", StringComparison.Ordinal) ||
            !uint.TryParse(accountSid.Substring(accountSid.LastIndexOf('-') + 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var rid) || rid < 1000)
            throw new ArgumentException("A dedicated non-system Windows account SID is required.", nameof(accountSid));
        this.accountSid = accountSid;
        this.acquirePrimaryToken = acquirePrimaryToken ?? throw new ArgumentNullException(nameof(acquirePrimaryToken));
        this.resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
    }

    /// <summary>Obtain a primary batch token for an account with the local batch logon right.
    /// Resolve the password from a protected store on demand. An account password must never be part of a launch command.</summary>
    public static SafeHandle LogonBatch(string username, string domain, SecureString password)
    {
        RequireWindows();
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(domain) || password == null || password.Length == 0)
            throw new ArgumentException("A Windows username, domain and password are required.");
        var secret = Marshal.SecureStringToGlobalAllocUnicode(password);
        try
        {
            Native.Check(Native.LogonUserW(username, domain, secret, 4 /* batch */, 0, out var token));
            return token;
        }
        finally { Marshal.ZeroFreeGlobalAllocUnicode(secret); }
    }

    public IModuleWorkerProcess Launch(ModuleRelease release)
    {
        var process = Start(resolve(release ?? throw new ArgumentNullException(nameof(release))));
        // A worker may use stderr, but arbitrary worker output must not become host logs.
        _ = Task.Run(() => process.StandardError.CopyToAsync(Stream.Null)).ContinueWith(
            t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return process;
    }

    /// <summary>Also usable for an isolated build with a separate account and fixed SDK path.
    /// Callers must concurrently drain FromWorker and StandardError and close ToWorker when finished.</summary>
    public WindowsModuleProcess Start(ModuleProcessSpec spec)
    {
        RequireWindows();
        if (spec == null) throw new ArgumentNullException(nameof(spec));
        string executable = LocalPath(spec.Executable);
        string directory = LocalPath(spec.WorkingDirectory);
        if (!File.Exists(executable) || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(directory)) throw new InvalidOperationException("Worker executable or directory unavailable.");
        var command = new StringBuilder(Quote(executable));
        foreach (var arg in spec.Arguments) command.Append(' ').Append(Quote(arg));
        if (command.Length >= 32767) throw new ArgumentException("Worker command exceeds the Windows limit.");
        var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            ["PATH"] = Environment.SystemDirectory
        };
        foreach (var pair in spec.Environment)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Contains('=') || pair.Key.Contains('\0') ||
                pair.Value == null || pair.Value.Contains('\0')) throw new ArgumentException("Invalid process environment.");
            variables.Add(pair.Key, pair.Value);
        }
        string block = string.Join("\0", variables.Select(v => v.Key + "=" + v.Value)) + "\0\0";

        using var primary = acquirePrimaryToken();
        if (primary == null || primary.IsInvalid || primary.IsClosed) throw new UnauthorizedAccessException("Worker token is unavailable.");
        using var restricted = Native.Restrict(primary, accountSid);
        var job = Native.CreateJobObjectW(IntPtr.Zero, null);
        try
        {
            Native.Check(!job.IsInvalid);
            var limits = new Native.JobLimits { Basic = new Native.BasicLimits { Flags = 0x2000 /* kill on close */ } };
            Native.Check(Native.SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<Native.JobLimits>()));
            var streams = new List<AnonymousPipeServerStream>();
            try
            {
                foreach (var direction in new[] { PipeDirection.Out, PipeDirection.In, PipeDirection.In })
                    streams.Add(new AnonymousPipeServerStream(direction, HandleInheritability.Inheritable));
                var info = Native.StartSuspended(restricted, executable, command, directory, block, streams);
                using var thread = new SafeFileHandle(info.Thread, true);
                var process = new SafeFileHandle(info.Process, true);
                try
                {
                    Native.Check(Native.AssignProcessToJobObject(job, process));
                    Native.Check(Native.ResumeThread(thread) != uint.MaxValue);
                    return new WindowsModuleProcess(job, process, info.ProcessId, streams);
                }
                catch
                {
                    Native.TerminateProcess(process, 1);
                    process.Dispose();
                    throw;
                }
            }
            catch
            {
                foreach (var stream in streams) stream.Dispose();
                throw;
            }
        }
        catch { job.Dispose(); throw; }
    }

    private static void RequireWindows()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) throw new PlatformNotSupportedException("Windows service required.");
    }

    private static string LocalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Length < 3 ||
            path[1] != ':' || path[2] != '\\' || path.IndexOf(':', 2) >= 0)
            throw new ArgumentException("Expected an absolute drive path.");
        var full = Path.GetFullPath(path);
        if (new DriveInfo(full.Substring(0, 3)).DriveType != DriveType.Fixed)
            throw new ArgumentException("Expected a local fixed drive.");
        return full;
    }

    private static string Quote(string argument)
    {
        if (argument == null || argument.Contains('\0')) throw new ArgumentException("Invalid process argument.");
        var value = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\') { slashes++; continue; }
            value.Append('\\', c == '"' ? 2 * slashes + 1 : slashes).Append(c);
            slashes = 0;
        }
        return value.Append('\\', 2 * slashes).Append('"').ToString();
    }

    private static class Native
    {
        internal static void Check(bool result)
        {
            if (!result) throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        private static IntPtr Info(SafeHandle token, int kind)
        {
            GetTokenInformation(token, kind, IntPtr.Zero, 0, out int size);
            if (size <= 0 || size > 4 * 1024 * 1024) throw new Win32Exception(Marshal.GetLastWin32Error());
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Check(GetTokenInformation(token, kind, buffer, size, out _));
                return buffer;
            }
            catch { Marshal.FreeHGlobal(buffer); throw; }
        }

        private static string Sid(IntPtr sid)
        {
            Check(ConvertSidToStringSidW(sid, out var text));
            try { return Marshal.PtrToStringUni(text) ?? throw new InvalidDataException("Invalid SID."); }
            finally { LocalFree(text); }
        }

        internal static SafeHandle Restrict(SafeHandle token, string expected)
        {
            Check(OpenProcessToken(GetCurrentProcess(), 8 /* query */, out var host));
            using (host)
            {
                var current = Info(host, 1);
                try
                {
                    if (Sid(Marshal.ReadIntPtr(current)) == expected)
                        throw new UnauthorizedAccessException("The host and worker need separate accounts.");
                }
                finally { Marshal.FreeHGlobal(current); }
            }
            var elevation = Info(token, 20);
            try
            {
                if (Marshal.ReadInt32(elevation) != 0) throw new UnauthorizedAccessException("Elevated worker token.");
            }
            finally { Marshal.FreeHGlobal(elevation); }

            var groups = Info(token, 2);
            try
            {
                int count = Marshal.ReadInt32(groups);
                for (int n = 0; n < count; n++)
                {
                    string sid = Sid(Marshal.ReadIntPtr(groups, IntPtr.Size + n * Marshal.SizeOf<SidAndAttributes>()));
                    // Also reject disabled / deny-only administrator membership, as on a split UAC token.
                    if (sid == "S-1-5-32-544" || sid == "S-1-5-32-551" || sid == "S-1-5-32-549" ||
                        (sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) && (sid.EndsWith("-512", StringComparison.Ordinal) ||
                        sid.EndsWith("-518", StringComparison.Ordinal) || sid.EndsWith("-519", StringComparison.Ordinal))))
                        throw new UnauthorizedAccessException("Worker account has privileged membership.");
                }
            }
            finally { Marshal.FreeHGlobal(groups); }

            var user = Info(token, 1);
            try
            {
                var sid = new SidAndAttributes { Sid = Marshal.ReadIntPtr(user) };
                if (Sid(sid.Sid) != expected) throw new UnauthorizedAccessException("Worker account SID mismatch.");
                return RestrictWrites(token, sid);
            }
            finally { Marshal.FreeHGlobal(user); }
        }

        private static SafeFileHandle RestrictWrites(SafeHandle token, SidAndAttributes user)
        {
            // Windows uses World in the restricting list of a restricted service.
            // The .NET host needs it to initialize shared runtime objects. A write
            // must still pass the original token and this second access check.
            // Never grant Everyone write access on a protected deployment path.
            Check(ConvertStringSidToSidW("S-1-1-0", out var world));
            try
            {
                var restricting = new[] { user, new SidAndAttributes { Sid = world } };
                Check(CreateRestrictedToken(token, 0x1 | 0x8, 0, IntPtr.Zero, 0, IntPtr.Zero,
                    restricting.Length, restricting, out var result));
                return result;
            }
            finally { LocalFree(world); }
        }

        internal static ProcessInfo StartSuspended(SafeHandle token, string executable, StringBuilder command,
            string directory, string environment, List<AnonymousPipeServerStream> streams)
        {
            IntPtr size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            Check(size != IntPtr.Zero);
            IntPtr attributes = Marshal.AllocHGlobal(size);
            try
            {
                Check(InitializeProcThreadAttributeList(attributes, 1, 0, ref size));
                try
                {
                    var handles = streams.Select(s => s.ClientSafePipeHandle.DangerousGetHandle()).ToArray();
                    IntPtr list = Marshal.AllocHGlobal(IntPtr.Size * handles.Length);
                    try
                    {
                        Marshal.Copy(handles, 0, list, handles.Length);
                        Check(UpdateProcThreadAttribute(attributes, 0, (IntPtr)0x20002, list,
                            (IntPtr)(IntPtr.Size * handles.Length), IntPtr.Zero, IntPtr.Zero));
                        var startup = new StartupInfoEx
                        {
                            Size = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100, Input = handles[0],
                            Output = handles[1], Error = handles[2], Attributes = attributes
                        };
                        // Suspended until job ownership is established. The only inherited handles are stdio.
                        // An explicit empty string lets Windows select the worker's own
                        // window station. Null can inherit an inaccessible service desktop.
                        startup.Desktop = Marshal.StringToHGlobalUni(string.Empty);
                        try
                        {
                            Check(CreateProcessAsUserW(token, executable, command, IntPtr.Zero, IntPtr.Zero, true,
                                0x08000000 | 0x00080000 | 0x400 | 0x4, environment, directory, ref startup, out var info));
                            return info;
                        }
                        finally { Marshal.FreeHGlobal(startup.Desktop); }
                    }
                    finally { Marshal.FreeHGlobal(list); }
                }
                finally { DeleteProcThreadAttributeList(attributes); }
            }
            finally
            {
                Marshal.FreeHGlobal(attributes);
                foreach (var stream in streams) stream.DisposeLocalCopyOfClientHandle();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SidAndAttributes { internal IntPtr Sid; internal uint Attributes; }
        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfoEx
        {
            internal int Size;
            internal IntPtr Reserved, Desktop, Title;
            internal int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
            internal short Show, ReservedSize;
            internal IntPtr ReservedPointer, Input, Output, Error, Attributes;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct ProcessInfo { internal IntPtr Process, Thread; internal int ProcessId, ThreadId; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct BasicLimits
        {
            internal long PerProcess, PerJob;
            internal uint Flags;
            internal UIntPtr Minimum, Maximum;
            internal uint Active;
            internal UIntPtr Affinity;
            internal uint Priority, Schedule;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct JobLimits
        {
            internal BasicLimits Basic;
            internal ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
            internal UIntPtr ProcessBytes, JobBytes, PeakProcessBytes, PeakJobBytes;
        }

        [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern bool LogonUserW(string name, string domain, IntPtr password, int type, int provider, out SafeFileHandle token);
        [DllImport("advapi32", SetLastError = true)]
        private static extern bool GetTokenInformation(SafeHandle token, int kind, IntPtr info, int size, out int required);
        [DllImport("advapi32", SetLastError = true, ExactSpelling = true)]
        private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr text);
        [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool ConvertStringSidToSidW(string text, out IntPtr sid);
        [DllImport("kernel32")]
        private static extern IntPtr LocalFree(IntPtr memory);
        [DllImport("kernel32")]
        private static extern IntPtr GetCurrentProcess();
        [DllImport("advapi32", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, int access, out SafeFileHandle token);
        [DllImport("advapi32", SetLastError = true)]
        private static extern bool CreateRestrictedToken(SafeHandle token, int flags, int disableCount, IntPtr disabled,
            int deleteCount, IntPtr deleted, int restrictCount, [In] SidAndAttributes[] restricting, out SafeFileHandle restricted);
        [DllImport("kernel32", SetLastError = true, ExactSpelling = true)]
        internal static extern SafeFileHandle CreateJobObjectW(IntPtr attrs, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [DllImport("kernel32", SetLastError = true)]
        internal static extern bool SetInformationJobObject(SafeHandle job, int kind, ref JobLimits limits, int size);
        [DllImport("kernel32", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr attrs, int count, int flags, ref IntPtr size);
        [DllImport("kernel32", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(IntPtr attrs, int flags, IntPtr attribute, IntPtr value, IntPtr size,
            IntPtr old, IntPtr returned);
        [DllImport("kernel32")]
        private static extern void DeleteProcThreadAttributeList(IntPtr attrs);
        [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool CreateProcessAsUserW(SafeHandle token, string executable, StringBuilder command,
            IntPtr processAttributes, IntPtr threadAttributes, bool inherit, int flags, [MarshalAs(UnmanagedType.LPWStr)] string environment,
            string directory, ref StartupInfoEx startup, out ProcessInfo process);
        [DllImport("kernel32", SetLastError = true)]
        internal static extern bool AssignProcessToJobObject(SafeHandle job, SafeFileHandle process);
        [DllImport("kernel32", SetLastError = true)]
        internal static extern uint ResumeThread(SafeFileHandle thread);
        [DllImport("kernel32", SetLastError = true)]
        internal static extern bool TerminateProcess(SafeFileHandle process, int exitCode);
    }
}

/// <summary>Owns the entire worker job and redirected binary streams. Dispose to cancel the process tree.</summary>
public sealed class WindowsModuleProcess : IModuleWorkerProcess
{
    private readonly SafeFileHandle job;
    private readonly SafeFileHandle process;
    private int disposed;

    internal WindowsModuleProcess(SafeFileHandle job, SafeFileHandle process, int processId, List<AnonymousPipeServerStream> streams)
    {
        this.job = job;
        this.process = process;
        ProcessId = processId;
        ToWorker = streams[0];
        FromWorker = streams[1];
        StandardError = streams[2];
    }
    public int ProcessId { get; }
    public Stream ToWorker { get; }
    public Stream FromWorker { get; }
    public Stream StandardError { get; }

    /// <summary>Wait without taking ownership away from the caller. Dispose on cancellation to terminate the job.</summary>
    public Task<int> WaitForExitAsync(CancellationToken token = default) => Task.Run(() =>
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            uint status = WaitForSingleObject(process, 100);
            if (status == 0)
            {
                if (!GetExitCodeProcess(process, out int result)) throw new Win32Exception(Marshal.GetLastWin32Error());
                return result;
            }
            if (status != 258) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }, token);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        job.Dispose();
        process.Dispose();
        ToWorker.Dispose();
        FromWorker.Dispose();
        StandardError.Dispose();
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle process, int milliseconds);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeFileHandle process, out int code);
}
