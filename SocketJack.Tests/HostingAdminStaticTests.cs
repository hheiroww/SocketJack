using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SocketJack.Hosting;
using SocketJack.Net;

namespace SocketJack.Tests;

[TestClass]
public sealed class HostingAdminStaticTests
{
    private const string Site = "example";
    private const string Domain = "www.example.test";

    private static JsonElement Command(AdminPanel panel, object body) =>
        JsonSerializer.SerializeToElement(panel.ExecuteAsAdministrator("operator", JsonSerializer.SerializeToElement(body)));

    private static HttpRequest Request(string path, string host = Domain, string method = "GET")
    {
        var request = new HttpRequest { Host = host, Method = method, Path = path, Version = "HTTP/1.1" };
        request.Context = new HttpContext { Request = request };
        return request;
    }

    private static JsonElement Commit(AdminPanel panel, int revision, string content, string path = "index.html") =>
        Command(panel, new { action = "source.commit", site = Site, branch = "main", revision, path, message = "Update page", content });

    private static MutableTcpServer Server() =>
        new MutableTcpServer(new NetworkOptions { UsePeerToPeer = false, UseCompression = false, Logging = false }, 0, "Hosting");

    private static string Read(AdminPanel panel, int expected = 200, string path = "/news/")
    {
        var request = Request(path);
        Assert.IsTrue(panel.TryServeStatic(request));
        Assert.AreEqual(expected, request.Context.StatusCodeNumber);
        var response = request.Context.Response;
        StringAssert.Contains(response.Headers["Content-Security-Policy"], "sandbox");
        Assert.AreEqual("nosniff", response.Headers["X-Content-Type-Options"]);
        return Encoding.UTF8.GetString(response.BodyBytes);
    }

    private static void Reject(Action operation)
    {
        bool denied = false;
        try { operation(); }
        catch (ArgumentException) { denied = true; }
        Assert.IsTrue(denied);
    }

    [TestMethod]
    public void CheckedStaticAssetsRequireVerifiedMountAndSupportAtomicRollback()
    {
        var folder = Path.Combine(Path.GetTempPath(), "static-" + Guid.NewGuid().ToString("N"));
        var panel = new AdminPanel(folder);
        using var server = Server();
        panel.Register(server, "https://admin.example.test");
        panel.Bootstrap("operator", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        Command(panel, new { action = "sites.create", site = Site, domain = Domain, prefix = "/news" });
        Reject(() => Command(panel, new { action = "domains.add", site = Site, domain = "admin.example.test" }));
        Reject(() => Command(panel, new { action = "sites.start", site = Site }));
        foreach (var name in new[] { "../parent.txt", "web.config", "worker.dll", ".env", "bin/index.html", "x.js", "a%2fb.txt", "/index.html", "app.csproj" })
            Reject(() => Commit(panel, 0, "invalid", name));
        Assert.ThrowsException<UnauthorizedAccessException>(() =>
            panel.ExecuteAsAdministrator("unknown", JsonSerializer.SerializeToElement(new { action = "source" })));
        Commit(panel, 0, "<main>First</main>");
        Assert.IsFalse(panel.TryServeStatic(Request("/news/")));
        panel.VerifyTxt = (name, value) => name == "_socketjack." + Domain && value.Length > 20;
        Command(panel, new { action = "domains.verify", site = Site, domain = Domain });
        Command(panel, new { action = "sites.start", site = Site });
        Assert.AreEqual("<main>First</main>", Read(panel));
        Assert.IsFalse(panel.TryServeStatic(Request("/news/", "admin.example.test")));
        Assert.IsFalse(panel.TryServeStatic(Request("/news/", Domain, "POST")));
        Assert.IsFalse(panel.TryServeStatic(Request("/newspaper/")));
        Assert.AreEqual("", Read(panel, 404, "/news/../hosting-admin.json"));
        var before = Request("/news/index.html");
        Assert.IsTrue(panel.TryServeStatic(before));
        var head = Request("/news/index.html", Domain, "HEAD");
        Assert.IsTrue(panel.TryServeStatic(head));
        Assert.AreEqual(0, head.Context.Response.BodyBytes.Length);

        Reject(() => Commit(panel, 0, "stale"));
        Commit(panel, 1, "<script>blocked</script>");
        Assert.AreEqual("<main>First</main>", Read(panel));
        var issue = Command(panel, new { action = "errors" }).GetProperty("rows")[0];
        Assert.AreEqual("SJS004", issue.GetProperty("code").GetString());
        Assert.AreEqual("index.html", issue.GetProperty("path").GetString());
        Commit(panel, 2, "<main>Second</main>");
        Assert.AreEqual("<main>Second</main>", Read(panel));
        Assert.AreEqual("<main>First</main>", Encoding.UTF8.GetString(before.Context.Response.BodyBytes));
        var deployment = Command(panel, new { action = "deployments" }).GetProperty("rows")[0];
        Assert.AreEqual(3, deployment.GetProperty("liveRevision").GetInt32());
        var rollback = new { action = "rollback", site = Site, releaseId = deployment.GetProperty("releaseId").GetString() };
        Command(panel, rollback);
        Reject(() => Command(panel, rollback));
        Assert.AreEqual("<main>First</main>", Read(panel));
        var source = Command(panel, new { action = "source.read", site = Site, branch = "main", path = "index.html", revision = 3 });
        Assert.AreEqual("<main>Second</main>", source.GetProperty("content").GetString());
        using var other = Server();
        var reopened = new AdminPanel(folder);
        reopened.Register(other, "https://admin.example.test");
        Assert.AreEqual("<main>First</main>", Read(reopened));
        Command(reopened, new { action = "sites.stop", site = Site });
        Assert.IsFalse(reopened.TryServeStatic(Request("/news/")));
    }
}
