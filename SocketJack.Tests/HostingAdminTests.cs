using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SocketJack.Hosting;
using SocketJack.Net;

namespace SocketJack.Tests;

[TestClass]
public sealed class HostingAdminTests
{
    private static string Fresh() => Path.Combine(Path.GetTempPath(), "hosting-admin-" + Guid.NewGuid().ToString("N"));
    private static string Secret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    private static JsonElement Execute(AdminPanel panel, object command) =>
        JsonSerializer.SerializeToElement(panel.ExecuteAsAdministrator("operator", JsonSerializer.SerializeToElement(command)));

    [TestMethod]
    public void StandaloneUsersAndTicketsSurviveReopeningAndProtectLastAdmin()
    {
        string directory = Fresh(), pass = Secret();
        var panel = new AdminPanel(directory);
        panel.Bootstrap("operator", pass);
        Assert.ThrowsException<InvalidOperationException>(() => panel.Bootstrap("other", Secret()));
        Execute(panel, new { action = "users.create", id = "user", password = Secret() });
        var denied = false;
        try { Execute(panel, new { action = "users.update", id = "operator", enabled = false, admin = true, storage = 0, bandwidth = 0 }); }
        catch (ArgumentException) { denied = true; }
        Assert.IsTrue(denied);
        var users = Execute(panel, new { action = "users" });
        Assert.IsFalse(users.GetRawText().Contains("Hash", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(users.GetProperty("rows")[1].GetProperty("hosting").GetBoolean());
        Execute(panel, new { action = "users.update", id = "user", enabled = true, admin = false, storage = 123, bandwidth = 456 });
        string id = Execute(panel, new { action = "tickets.create", title = "Question", message = "Hello" }).GetProperty("id").GetString();
        Execute(panel, new { action = "tickets.reply", id, message = "Reply", fileName = "notes.txt", file = Convert.ToBase64String("OK"u8) });
        Execute(panel, new { action = "tickets.update", id, priority = "High", status = "Resolved", archived = true });
        var next = new AdminPanel(directory);
        Assert.AreEqual((456L,123L), next.Limits("user"));
        var item = Execute(next, new { action = "tickets" }).GetProperty("rows")[0];
        Assert.AreEqual("Resolved", item.GetProperty("status").GetString());
        Assert.IsTrue(item.GetProperty("archived").GetBoolean());
        Assert.AreEqual(2, Execute(next, new { action = "tickets.read", id }).GetProperty("rows").GetArrayLength());
        Assert.IsFalse(File.ReadAllText(Path.Combine(directory, "hosting-admin.json")).Contains(pass));
        Assert.AreEqual(6, Execute(next, new { action = "audit" }).GetProperty("rows").GetArrayLength());
    }

    [TestMethod]
    public void CountsVisitsAndRedactsSensitiveFields()
    {
        var panel = new AdminPanel(Fresh());
        var visitor = Guid.NewGuid();
        panel.RecordRequest("first", "GET", "/docs?secret=omit", 200, TimeSpan.FromMilliseconds(100), true, visitor);
        panel.RecordRequest("first", "GET", "/docs#fragment", 500, TimeSpan.FromMilliseconds(200), true, visitor);
        var logs = Execute(panel, new { action = "logs" });
        Assert.IsFalse(logs.GetRawText().Contains("secret"));
        Assert.IsFalse(logs.GetRawText().Contains("fragment"));
        Assert.IsFalse(logs.GetRawText().Contains(visitor.ToString()));
        var analytics = Execute(panel, new { action = "traffic" }).GetProperty("rows")[0];
        Assert.AreEqual(1, analytics.GetProperty("visits").GetInt32());
        Assert.AreEqual(200, analytics.GetProperty("p95Ms").GetInt32());
        Assert.AreEqual(1, analytics.GetProperty("errors").GetInt32());
    }

    private static async Task<HttpDispatchResult> Post(MutableTcpServer server, object content, string cookie = "", bool admin = true,
        string origin = "https://example.test")
    {
        var request = new HttpRequest
        {
            Method = "POST", Host = "example.test", HostName = "example.test", Version = "HTTP/1.1",
            Path = admin ? "/Admin/api/hosting" : "/Account/Hosting/api",
            Body = JsonSerializer.Serialize(content)
        };
        request.Headers["Host"] = request.Host;
        request.Headers["Cookie"] = cookie;
        request.Headers["Content-Type"] = "application/json";
        request.Headers["X-SocketJack-Admin"] = "1";
        request.Headers["Origin"] = origin;
        return await server.DispatchMappedHttpRequestAsync(null, request);
    }

    private static async Task<string> Login(MutableTcpServer server, string username, string password, bool admin)
    {
        var res = await Post(server, new { action = "login", username, password }, "", admin);
        Assert.AreEqual(200, res.Response.StatusCodeNumber);
        string header = res.Response.Headers["Set-Cookie"];
        StringAssert.Contains(header, "Secure; HttpOnly");
        return header.Split(';')[0];
    }

    [TestMethod]
    public async Task AccountCannotPublishOrModifyAnotherSiteAndRevocationEndsSession()
    {
        var panel = new AdminPanel(Fresh());
        var pass = Secret();
        panel.Bootstrap("operator", pass);
        using var server = new MutableTcpServer(new NetworkOptions { UsePeerToPeer = false, UseCompression = false, Logging = false }, 0, "Hosting");
        panel.Register(server, "https://example.test");
        Assert.ThrowsException<InvalidOperationException>(() => server.AdminSuiteEnabled = true);
        Assert.ThrowsException<InvalidOperationException>(() => panel.Register(server, "https://example.test"));
        Assert.IsFalse(server.SqlAdminPanelEnabled);
        StringAssert.Contains(AdminPanel.Html, "Ticket center");
        Assert.AreEqual(401, (await Post(server, new { action = "users" })).Response.StatusCodeNumber);
        var admin = await Login(server, "operator", pass, true);
        Assert.AreEqual(403, (await Post(server, new { action = "sites" }, admin, true, "https://other.test")).Response.StatusCodeNumber);
        var ownerPass = Secret();
        Execute(panel, new { action = "users.create", id = "owner", password = ownerPass });
        string owner = await Login(server, "owner", ownerPass, false);
        var create = new { action = "sites.create", site = "first", domain = "site.test", owner = "other" };
        Assert.AreEqual(403, (await Post(server, create, owner, false)).Response.StatusCodeNumber);
        Execute(panel, new { action = "users.hosting", id = "owner", hosting = true });
        Assert.AreEqual(401, (await Post(server, create, owner, false)).Response.StatusCodeNumber);
        owner = await Login(server, "owner", ownerPass, false);
        Assert.AreEqual(200, (await Post(server, create, owner, false)).Response.StatusCodeNumber);
        Assert.AreEqual(403, (await Post(server, new { action = "sites.start", site = "first" }, owner, false)).Response.StatusCodeNumber);
        Assert.AreEqual(403, (await Post(server, new { action = "users" }, owner, true)).Response.StatusCodeNumber);
        Execute(panel, new { action = "sites.create", site = "second", domain = "site.test" });
        var ownerSites = await Post(server, new { action = "sites" }, owner, false);
        string owners = Encoding.UTF8.GetString(ownerSites.BodyBytes);
        StringAssert.Contains(owners, "\"owner\":\"owner\"");
        Assert.IsFalse(owners.Contains("second"));
        Assert.AreEqual(2, Execute(panel, new { action = "sites" }).GetProperty("rows").GetArrayLength());
        Assert.AreEqual(403, (await Post(server, new { action = "domains.remove", site = "second", domain = "site.test" }, owner, false)).Response.StatusCodeNumber);
        var verify = new { action = "domains.verify", site = "first", domain = "site.test" };
        Assert.AreEqual(400, (await Post(server, verify, owner, false)).Response.StatusCodeNumber);
        Assert.AreEqual(0, panel.ActiveRoutes().Count);
        panel.VerifyTxt = (name, token) => name == "_socketjack.site.test" && token.Length > 30;
        Assert.AreEqual(200, (await Post(server, verify, owner, false)).Response.StatusCodeNumber);
        Execute(panel, new { action = "sites.start", site = "first" });
        Assert.AreEqual(("first", "site.test", "/"), panel.ActiveRoutes().Single());
        var called = false;
        panel.HostingAction = (actor, body) => { called = true; return new { actor }; };
        Assert.AreEqual(403, (await Post(server, new { action = "source.commit" }, owner, false)).Response.StatusCodeNumber);
        Assert.IsFalse(called);
        Assert.AreEqual(200, (await Post(server, new { action = "source" }, admin)).Response.StatusCodeNumber);
        Assert.IsTrue(called);
        Execute(panel, new { action = "users.hosting", id = "owner", hosting = false });
        Assert.AreEqual(401, (await Post(server, new { action = "sites" }, owner, false)).Response.StatusCodeNumber);
    }
}

[TestClass]
public sealed class HostingBuildTests
{
    [TestMethod]
    public void BuildDiagnosticsOnlyExposeRelativeLocationsAndKnownCodes()
    {
        var d = new DotNetModuleBuild.Diagnostics();
        var text = "unsafe build log\n" +
            @"D:\build\source\Project\Program.cs(21,8): error CS1002: raw compiler output" + "\r\n" +
            @"C:\outside\Shared.cs(1,2): warning CS0103: private message";
        using var lines = new MemoryStream(Encoding.UTF8.GetBytes(text));
        d.Drain(lines, @"D:\build\source");
        var candidate = d.Result("mock");
        Assert.IsFalse(candidate.TestsPassed);
        Assert.AreEqual(2, candidate.Diagnostics.Length);
        Assert.AreEqual("Project/Program.cs", candidate.Diagnostics[0].Path);
        Assert.AreEqual(21, candidate.Diagnostics[0].Line);
        Assert.AreEqual(8, candidate.Diagnostics[0].Column);
        Assert.AreEqual("CS1002", candidate.Diagnostics[0].Code);
        Assert.AreEqual("", candidate.Diagnostics[1].Path);
        Assert.AreEqual("warning", candidate.Diagnostics[1].Severity);
        var json = JsonSerializer.Serialize(candidate);
        Assert.IsFalse(json.Contains("unsafe"));
        Assert.IsFalse(json.Contains("private message"));
        Assert.IsFalse(json.Contains("raw compiler output"));
    }

    [TestMethod]
    public async Task MissingLockOrIdentityCannotStageAnArtifact()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        var launcher = new WindowsModuleLauncher("S-1-5-21-1000-1000-1000-2000", () => throw new UnauthorizedAccessException(),
            _ => throw new NotSupportedException());
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        Assert.ThrowsException<ArgumentException>(() => new DotNetModuleBuild(launcher, path, root, "../A.csproj", "Tests.csproj", "A.dll"));
        var runner = new DotNetModuleBuild(launcher, path, root, "A.csproj", "Tests/Tests.vbproj", "A.dll");
        var source = new SourceRevision();
        var called = false;
        Task Stage(string id, IReadOnlyDictionary<string, byte[]> files) { called = true; return Task.CompletedTask; }
        var denied = await runner.BuildAsync(source, Stage);
        Assert.AreEqual("SJ1001", denied.Diagnostics.Single().Code);
        foreach (var name in new[] { "A.csproj", "Tests/Tests.vbproj", "packages.lock.json", "Tests/packages.lock.json" })
            source.Files.Add(name, Array.Empty<byte>());
        var noAccount = await runner.BuildAsync(source, Stage);
        Assert.IsFalse(noAccount.Compiled);
        Assert.AreEqual("SJ1006", noAccount.Diagnostics.Single().Code);
        Assert.IsFalse(called);
    }

    [TestMethod]
    public void PassingResultsAndPinnedSnapshotsAreRequired()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        Assert.IsFalse(DotNetModuleBuild.TestsPassed(root));
        var trx = Path.Combine(root, "result.trx");
        var document = "<TestRun><ResultSummary outcome='Completed'><Counters total='1' executed='1' passed='1' failed='0' error='0'/></ResultSummary></TestRun>";
        File.WriteAllText(trx, document);
        Assert.IsTrue(DotNetModuleBuild.TestsPassed(root));
        File.WriteAllText(trx, document.Replace("passed='1'", "passed='0'"));
        Assert.IsFalse(DotNetModuleBuild.TestsPassed(root));
        var dir = Directory.CreateDirectory(Path.Combine(root, "wwwroot"));
        var file = Path.Combine(dir.FullName, "index.html");
        File.WriteAllText(file, "<main>First</main>");
        var snapshot = DotNetModuleBuild.Snapshot(root, default);
        File.WriteAllText(file, "<main>Next</main>");
        Assert.AreEqual("<main>First</main>", Encoding.UTF8.GetString(snapshot["wwwroot/index.html"]));
        using var pin = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.ThrowsException<InvalidDataException>(() => DotNetModuleBuild.Snapshot(root, default));
    }
}
