using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;
using SocketJack.Hosting;

namespace SocketJack.Tests;

[TestClass]
public sealed class WindowsModuleLauncherTests
{
    // Test the two native operations independently of account enrollment. The public
    // launcher must still reject a worker running as its host.
    static readonly Type Native = typeof(WindowsModuleLauncher).GetNestedType("Native", BindingFlags.NonPublic);

    static object Call(string name, params object[] arguments) =>
        Native.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, arguments);

    [TestMethod]
    public async Task RestrictedCallerCanStartRuntimeWithOnlyUserAndWorldRestrictingSids()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var impersonation = WindowsIdentity.GetCurrent(true);
        if (impersonation != null) Assert.Inconclusive("Requires a non-impersonating Windows process.");
        using var caller = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate | TokenAccessLevels.AssignPrimary);
        if (caller.IsSystem || !caller.IsAuthenticated || caller.User == null || !caller.User.IsAccountSid() ||
            new WindowsPrincipal(caller).IsInRole(WindowsBuiltInRole.Administrator))
            Assert.Inconclusive("Requires a non-elevated user account.");

        using var restricted = RestrictCurrentUser(caller);
        AssertRestrictingSids(restricted, caller.User);
        await RunDotnet(restricted);
    }

    [SupportedOSPlatform("windows")]
    static SafeFileHandle RestrictCurrentUser(WindowsIdentity caller)
    {
        var user = (IntPtr)Call("Info", caller.AccessToken, 1); // TokenUser
        try
        {
            var sid = Native.GetNestedType("SidAndAttributes", BindingFlags.NonPublic);
            var attributes = Marshal.PtrToStructure(user, sid);
            return (SafeFileHandle)Call("RestrictWrites", caller.AccessToken, attributes);
        }
        finally { Marshal.FreeHGlobal(user); }
    }

    [SupportedOSPlatform("windows")]
    static void AssertRestrictingSids(SafeHandle token, SecurityIdentifier user)
    {
        var groups = (IntPtr)Call("Info", token, 11); // TokenRestrictedSids
        try
        {
            Assert.AreEqual(2, Marshal.ReadInt32(groups));
            var stride = Marshal.SizeOf(Native.GetNestedType("SidAndAttributes", BindingFlags.NonPublic));
            var sids = new HashSet<SecurityIdentifier>();
            for (int i = 0; i < 2; i++)
                sids.Add(new SecurityIdentifier(Marshal.ReadIntPtr(groups, IntPtr.Size + i * stride)));
            Assert.IsTrue(sids.Contains(user));
            Assert.IsTrue(sids.Contains(new SecurityIdentifier(WellKnownSidType.WorldSid, null)));
        }
        finally { Marshal.FreeHGlobal(groups); }
    }

    [SupportedOSPlatform("windows")]
    static async Task RunDotnet(SafeHandle token)
    {
        // Resolve the same framework installation that loaded this test assembly.
        var root = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory()).Parent?.Parent?.Parent;
        if (root == null || !File.Exists(Path.Combine(root.FullName, "dotnet.exe")))
            Assert.Inconclusive("Requires a framework-dependent .NET installation.");
        string exe = Path.Combine(root.FullName, "dotnet.exe");
        string environment = "DOTNET_EnableDiagnostics=0\0PATH=" + Environment.SystemDirectory +
            "\0SystemRoot=" + Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\0\0";
        using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var start = Call("StartSuspended", token, exe, new StringBuilder($"\"{exe}\" --list-runtimes"),
            root.FullName, environment, new List<AnonymousPipeServerStream> { input, output, error });
        object Field(string name) => start.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(start);
        using var process = new SafeFileHandle((IntPtr)Field("Process"), true);
        using var thread = new SafeFileHandle((IntPtr)Field("Thread"), true);
        bool exited = false;
        try
        {
            using var child = Process.GetProcessById((int)Field("ProcessId"));
            using var reader = new StreamReader(output);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var stdout = reader.ReadToEndAsync(deadline.Token);
            var stderr = error.CopyToAsync(Stream.Null, deadline.Token);
            Assert.AreNotEqual(uint.MaxValue, (uint)Call("ResumeThread", thread));
            await child.WaitForExitAsync(deadline.Token);
            exited = true;
            await Task.WhenAll(stdout, stderr);
            Assert.AreEqual(0, child.ExitCode, $"Runtime exited with 0x{child.ExitCode:X8}.");
            Assert.IsTrue((await stdout).Contains("Microsoft.NETCore.App ", StringComparison.Ordinal));
        }
        finally
        {
            if (!exited) Call("TerminateProcess", process, 1);
        }
    }
}
