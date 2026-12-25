using Microsoft.VisualStudio.TestTools.UnitTesting;
using SocketJack.Net;
using SocketJack.Serialization;
using System.Net;
using System.Reflection;
using System.Security;
using System.Security.Claims;

namespace SocketJack.Tests;

[TestClass, DoNotParallelize]
public sealed class InboundAuthorityTests {
    [AdministrativeMessage]
    public sealed class Command {
        public static int Writes;
        public int Marker { get => 0; set => Writes++; }
    }
    public sealed class Envelope { public Command Nested { get; set; } }
    public sealed class Ordinary { public int Value { get; set; } }

    static NetworkOptions Options(bool binary) {
        var options = new NetworkOptions { SafeMode = false, EnableCompatibilityNegotiation = false,
            EnablePatternCache = false, AutoReconnect = false, UsePeerToPeer = false };
        if (binary) options.Serializer = new BinarySerializer();
        options.Whitelist.Add(typeof(Command));
        options.Whitelist.Add(typeof(Envelope));
        options.Whitelist.Add(typeof(Ordinary));
        options.Authorization.RequireAuthentication = false;
        options.Authorization.AnonymousMessageTypes.Add(typeof(Command));
        return options;
    }
    static NetworkConnection Hosted(ISocket socket) => new(socket, null) {
        HostedStream = new MemoryStream(), EndPoint = new IPEndPoint(IPAddress.Loopback, 1)
    };
    static void Grant(NetworkConnection connection, string role = "Administrator") {
        connection.SetHostedEncryptedTransport(true);
        connection.SetAuthenticatedPrincipal(new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.Role, role) }, "local-test")), DateTimeOffset.UtcNow.AddMinutes(1));
    }

    [DataTestMethod, DataRow(false), DataRow(true)]
    public void ClientRequiresLocalAdministratorAndExplicitPolicyBeforeActivation(bool binary) {
        using var client = new SocketJack.Net.TcpClient(Options(binary));
        using var connection = Hosted(client);
        var options = client.Options;
        object Read(Type type, object data) => InboundMessageDecoder.Read(client, connection,
            options.Serializer.Serialize(new Wrapper { Type = type.FullName, value = data }));
        object Attempt() => Read(typeof(Command), new { Marker = 1 });
        Command.Writes = 0;
        Assert.AreEqual(4, ((Ordinary)Read(typeof(Ordinary), new { Value = 4 })).Value);
        options.Authorization.AuthorizeMessage = _ => true;
        Assert.ThrowsException<SecurityException>(() => Attempt());
        Assert.ThrowsException<SecurityException>(() => Read(typeof(Envelope), new { Nested = new { Marker = 1 } }));
        Grant(connection, "User");
        Assert.ThrowsException<SecurityException>(() => Attempt());
        Grant(connection);
        Assert.ThrowsException<SecurityException>(() => Read(typeof(Envelope), new { Nested = new { Marker = 1 } }));
        Assert.ThrowsException<SecurityException>(() =>
            DeserializationTypePolicy.Validate(typeof(Command), client));
        options.Authorization.AuthorizeMessage = null;
        Assert.ThrowsException<SecurityException>(() => Attempt());
        options.Authorization.AuthorizeMessage = _ => throw new InvalidOperationException();
        Assert.ThrowsException<SecurityException>(() => Attempt());
        options.Authorization.AuthorizeMessage = _ => { connection.ClearAuthentication(); return true; };
        Assert.ThrowsException<SecurityException>(() => Attempt());
        Assert.AreEqual(0, Command.Writes);
        Grant(connection);
        options.Authorization.AuthorizeMessage = c => c.MessageType == typeof(Command);
        var allowed = Attempt();
        Assert.AreEqual(1, Command.Writes);
        InboundMessageSecurity.BeforeDispatch(client, connection, allowed, typeof(Command));
        connection.ClearAuthentication();
        Assert.ThrowsException<SecurityException>(() =>
            InboundMessageSecurity.BeforeDispatch(client, connection, allowed, typeof(Command)));
    }

    [TestMethod]
    public void AdministrativeRegistrationCannotReplaceProtocolChecksOrRevokeMidDecision() {
        using var server = new HttpServer(Options(false), 0);
        using var connection = Hosted(server);
        Grant(connection);
        var policy = server.Options.Authorization;
        policy.AuthorizeMessage = _ => true;
        policy.AdministrativeMessageTypes.Add(typeof(SocketJack.Net.P2P.PeerRedirect));
        Assert.ThrowsException<SecurityException>(() =>
            InboundMessageSecurity.RequireType(server, connection, typeof(SocketJack.Net.P2P.PeerRedirect)));
        policy.RequireAuthentication = true;
        policy.AuthorizeMessage = _ => { connection.ClearAuthentication(); return true; };
        Assert.ThrowsException<SecurityException>(() =>
            InboundMessageSecurity.RequireType(server, connection, typeof(Ordinary)));
    }

    [TestMethod]
    public void ReplacingOrDowngradingHostedTransportRequiresFreshIdentity() {
        using var server = new HttpServer(Options(false), 0);
        using var connection = Hosted(server);
        Grant(connection);
        Assert.IsTrue(connection.IsAuthenticated);
        connection.SetHostedEncryptedTransport(false);
        connection.SetHostedEncryptedTransport(true);
        Assert.IsFalse(connection.IsAuthenticated);
        Grant(connection);
        connection.HostedStream = new MemoryStream();
        Assert.IsFalse(connection.HasAuthenticatedEncryption);
        connection.SetHostedEncryptedTransport(true);
        Assert.IsNull(connection.AuthenticatedPrincipal);
    }

    [DataTestMethod, DataRow(false, false), DataRow(true, false), DataRow(false, true), DataRow(true, true)]
    public void TypedHttpRechecksApprovalAfterDecoding(bool hostRoute, bool revoke) {
        using var server = new HttpServer(Options(false), 0);
        using var connection = Hosted(server);
        Grant(connection);
        int callbacks = 0;
        Command.Writes = 0;
        server.Options.Authorization.AuthorizeMessage = _ => !revoke || Command.Writes == 0;
        HttpServer.RouteHandler<Command> handler = (_, _, _, _) => ++callbacks;
        if (hostRoute) server.MapHost("fixture.invalid", "POST", "/fixture", handler);
        else server.Map("POST", "/fixture", handler);
        var request = new HttpRequest {
            Method = "POST", Path = "/fixture", HostName = "fixture.invalid", Host = "fixture.invalid",
            Context = new HttpContext(), BodyBytes = server.Options.Serializer.Serialize(
                new Wrapper { Type = typeof(Command).FullName, value = new { Marker = 1 } })
        };
        var route = typeof(HttpServer).GetMethod("ResolveRouteObject", BindingFlags.NonPublic | BindingFlags.Instance);
        void Invoke() => route.Invoke(server, new object[] { connection, request, CancellationToken.None, Type.Missing });
        if (revoke) {
            var error = Assert.ThrowsException<TargetInvocationException>(Invoke);
            Assert.IsInstanceOfType<SecurityException>(error.InnerException);
        } else Invoke();
        Assert.AreEqual(1, Command.Writes);
        Assert.AreEqual(revoke ? 0 : 1, callbacks);
    }
}
