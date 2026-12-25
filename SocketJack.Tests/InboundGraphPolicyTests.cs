using Microsoft.VisualStudio.TestTools.UnitTesting;
using SocketJack.Net;
using SocketJack.Serialization;
using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using WireJson = SocketJack.Serialization.Json.JsonSerializer;

namespace SocketJack.Tests;

[TestClass, DoNotParallelize]
public sealed class InboundGraphPolicyTests {
    // All fixtures stay in memory. Only the marker's counters observe activation.
    public sealed class Marker {
        public static int Constructions;
        public static int Assignments;
        public Marker() => Constructions++;
        public int Value { get => 0; set => Assignments++; }
    }
    public sealed class Envelope<T> { public T Child { get; set; } }
    public sealed class FieldDto { public Marker Entry; }
    public abstract class IncludedBase { [JsonInclude] private Marker Entry { get; set; } }
    public sealed class IncludedDto : IncludedBase { }
    public sealed class MarkerList : List<Marker> { }
    public sealed class MarkerMap : Dictionary<string, Marker> { }
    public sealed class Input {
        [JsonIgnore] public Marker LocalOnly { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenReading)] public int Outbound { get; set; }
        public int ServerFlag { get; private set; }
        [JsonInclude] public int Included { get; private set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Value { get; set; }
    }

    [TestInitialize]
    public void ResetMarkers() => Marker.Constructions = Marker.Assignments = 0;

    static SocketJack.Net.UdpClient Receiver(bool binary, params Type[] allowed) {
        var options = new NetworkOptions { AutoReconnect = false, EnablePatternCache = false };
        if (binary) options.Serializer = new BinarySerializer();
        foreach (var type in allowed) options.Whitelist.Add(type);
        return new SocketJack.Net.UdpClient(options);
    }

    static T Read<T>(ISocket socket, object fields) {
        var codec = socket.Options.Serializer;
        var bytes = codec.Serialize(new Wrapper { Type = typeof(T).FullName, value = fields });
        return (T)codec.Deserialize(bytes).Unwrap(socket);
    }

    static void AssertInactive() {
        Assert.AreEqual(0, Marker.Constructions);
        Assert.AreEqual(0, Marker.Assignments);
    }

    [TestMethod]
    public void PublicFieldsFollowTheLiveJsonContractBeforeConstruction() {
        using var socket = Receiver(false, typeof(Envelope<FieldDto>), typeof(FieldDto));
        ((WireJson)socket.Options.Serializer).JsonOptions.IncludeFields = true;
        var fields = new { Child = new { Entry = new { Value = 1 } } };
        Assert.ThrowsException<TypeNotAllowedException>(() => Read<Envelope<FieldDto>>(socket, fields));
        AssertInactive();
        socket.Options.Whitelist.Add(typeof(Marker));
        Assert.IsNotNull(Read<Envelope<FieldDto>>(socket, fields).Child.Entry);
        Assert.AreEqual(1, Marker.Constructions);
        Assert.AreEqual(1, Marker.Assignments);
    }

    [DataTestMethod, DataRow(false), DataRow(true)]
    public void IncludedPrivateBasePropertiesAreCheckedBeforeActivation(bool binary) {
        using var socket = Receiver(binary, typeof(Envelope<IncludedDto>), typeof(IncludedDto));
        var fields = new { Child = new { Entry = new { Value = 1 } } };
        Assert.ThrowsException<TypeNotAllowedException>(() => Read<Envelope<IncludedDto>>(socket, fields));
        AssertInactive();
    }

    [DataTestMethod, DataRow(false), DataRow(true)]
    public void InheritedCollectionContractsRequireApprovedElements(bool binary) {
        using var socket = Receiver(binary, typeof(Envelope<MarkerList>), typeof(MarkerList),
            typeof(Envelope<MarkerMap>), typeof(MarkerMap));
        var list = new { Child = new[] { new { Value = 1 } } };
        var map = new { Child = new Dictionary<string, object> { ["item"] = new { Value = 1 } } };
        Assert.ThrowsException<TypeNotAllowedException>(() => Read<Envelope<MarkerList>>(socket, list));
        Assert.ThrowsException<TypeNotAllowedException>(() => Read<Envelope<MarkerMap>>(socket, map));
        AssertInactive();
        socket.Options.Whitelist.Add(typeof(Marker));
        Assert.AreEqual(1, Read<Envelope<MarkerList>>(socket, list).Child.Count);
        Assert.AreEqual(1, Read<Envelope<MarkerMap>>(socket, map).Child.Count);
        Assert.AreEqual(2, Marker.Constructions);
        Assert.AreEqual(2, Marker.Assignments);
    }

    [DataTestMethod, DataRow(false), DataRow(true)]
    public void LocalPropertiesRemainUntouchedAndWritableFieldsStillArrive(bool binary) {
        using var socket = Receiver(binary, typeof(Input), typeof(Marker));
        var result = Read<Input>(socket, new { LocalOnly = new { Value = 1 }, Outbound = 2, ServerFlag = 3, Included = 4, Value = 5 });
        AssertInactive();
        Assert.IsNull(result.LocalOnly);
        Assert.AreEqual(0, result.Outbound);
        Assert.AreEqual(0, result.ServerFlag);
        Assert.AreEqual(4, result.Included);
        Assert.AreEqual(5, result.Value);
    }

    [DataTestMethod, DataRow(false), DataRow(true)]
    public void IncompatibleNestedWrapperIsRejectedBeforeItsSetter(bool binary) {
        using var socket = Receiver(binary, typeof(Envelope<string>), typeof(Marker));
        var wrong = new Wrapper { Type = typeof(Marker).FullName, value = new { Value = 1 } };
        var error = Assert.ThrowsException<Exception>(() => Read<Envelope<string>>(socket, new { Child = wrong }));
        Assert.IsInstanceOfType(error.InnerException, typeof(SecurityException));
        AssertInactive();
    }

    [TestMethod]
    public void RuntimeCapabilitiesAndUntypedCollectionsStayDeniedEvenIfRegistered() {
        Type[] denied = { typeof(System.Diagnostics.ProcessStartInfo), typeof(System.IO.FileInfo),
            typeof(System.Reflection.AssemblyName), typeof(WireJson), typeof(System.Collections.ArrayList) };
        using var socket = Receiver(false, denied);
        foreach (var type in denied) {
            var error = Assert.ThrowsException<TypeNotAllowedException>(() => DeserializationTypePolicy.Validate(type, socket));
            Assert.AreEqual(type.FullName, error.Type);
        }
    }

    [TestMethod]
    public void JsonConverterNeverResolvesRuntimeTypesFromText() {
        var options = new WireJson().JsonOptions;
        Assert.ThrowsException<JsonException>(() => JsonSerializer.Deserialize<Type>("\"System.String\"", options));
        Assert.AreEqual("\"System.String\"", JsonSerializer.Serialize(typeof(string), options));
    }
}
