using System.Net;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SocketJack.Net;
using SocketJack.Net.Database;

namespace SocketJack.Tests;

[TestClass]
public sealed class FtpTests {
    [DataTestMethod]
    [DataRow(FtpDataConnectionMode.Passive, FtpSecurityMode.None)]
    [DataRow(FtpDataConnectionMode.Active, FtpSecurityMode.None)]
    [DataRow(FtpDataConnectionMode.ExtendedPassive, FtpSecurityMode.ExplicitTls)]
    [DataRow(FtpDataConnectionMode.ExtendedActive, FtpSecurityMode.ExplicitTls)]
    public async Task TransferAndManageFilesWithinTheAccountRoot(FtpDataConnectionMode dataMode, FtpSecurityMode securityMode) {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = cancellation.Token;
        string root = Path.Combine(Path.GetTempPath(), "socketjack-ftp-" + Guid.NewGuid().ToString("N"));
        string password = Guid.NewGuid().ToString("N");
        var users = new FtpUserStore();
        users.Add(new FtpUser { UserName = "local-test", Password = password, RootPath = root });
        using var certificate = securityMode == FtpSecurityMode.ExplicitTls ? DataServer.GenerateSelfSignedCertificate("CN=localhost") : null;
        using var server = new FtpServer(new NetworkOptions { BindAddress = IPAddress.Loopback }, 0, new FtpServerOptions {
            Authenticator = users,
            RequireTls = securityMode == FtpSecurityMode.ExplicitTls,
            ServerCertificate = certificate,
            PassivePortStart = 0,
            PassivePortEnd = 0
        });
        server.LogOutput += Console.WriteLine;
        try {
            Assert.IsTrue(server.Listen());
            int port = ((IPEndPoint)server.Socket.LocalEndPoint).Port;
            // The ephemeral loopback certificate is self-signed.
            using var client = new FtpClient { DataConnectionMode = dataMode, ValidateServerCertificate = false };
            await client.ConnectAsync("127.0.0.1", port, securityMode, token).WaitAsync(token);
            await client.LoginAsync("local-test", password, cancellationToken: token).WaitAsync(token);
            Assert.AreEqual("/", await client.PrintWorkingDirectoryAsync(token).WaitAsync(token));
            await client.CreateDirectoryAsync("reports", token).WaitAsync(token);
            await client.ChangeDirectoryAsync("reports", token).WaitAsync(token);

            byte[] payload = Encoding.UTF8.GetBytes("SocketJack FTP transfer");
            using var upload = new MemoryStream(payload);
            await client.UploadFileAsync(upload, "report.txt", cancellationToken: token).WaitAsync(token);
            await client.RenameAsync("report.txt", "renamed.txt", token).WaitAsync(token);
            Assert.AreEqual((long)payload.Length, await client.GetFileSizeAsync("renamed.txt", token).WaitAsync(token));
            var files = await client.ListDirectoryAsync(cancellationToken: token).WaitAsync(token);
            Assert.AreEqual("renamed.txt", files.Single().Name);

            using var download = new MemoryStream();
            await client.DownloadFileAsync("/reports/renamed.txt", download, cancellationToken: token).WaitAsync(token);
            CollectionAssert.AreEqual(payload, download.ToArray());
            await client.ChangeToParentDirectoryAsync(token).WaitAsync(token);
            Assert.AreEqual("/", await client.PrintWorkingDirectoryAsync(token).WaitAsync(token));
            await client.DisconnectAsync(token).WaitAsync(token);
        } finally {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void AnonymousFtpRequiresOptIn() {
        Assert.IsFalse(new FtpServerOptions().AllowAnonymous);
    }
}
