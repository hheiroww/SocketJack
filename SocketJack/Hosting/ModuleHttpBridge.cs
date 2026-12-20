#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SocketJack.Hosting;

/// <summary>The host supplies the decoded path and verified principal. Headers and queries are allowlisted.
/// The body belongs to the application. Never route authentication or credential exchange endpoints here.</summary>
public sealed class ModuleHttpRequest
{
    public string Method { get; set; } = "GET";
    public string Path { get; set; } = "/";
    public string? Principal { get; set; }
    public bool IsWebSocket { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Query { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ModuleHttpResponse
{
    public int StatusCode { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Base class for workers using the built-in streaming HTTP protocol.</summary>
public abstract class ModuleHttpApplication : IWebsiteModule
{
    public abstract Task<bool> ReadyAsync(CancellationToken token);
    public virtual void Dispose() { }
    protected abstract Task HandleAsync(ModuleHttpContext context, CancellationToken token);

    public async Task DispatchAsync(ModuleExchange exchange, CancellationToken token)
    {
        var request = JsonSerializer.Deserialize<ModuleHttpRequest>(exchange.Metadata)
            ?? throw new InvalidDataException("Expected HTTP metadata.");
        ModuleHttpBridge.Validate(request);
        var context = new ModuleHttpContext(request, exchange);
        await HandleAsync(context, token).ConfigureAwait(false);
        if (!context.Started) throw new InvalidOperationException("The module did not start a response.");
    }
}

public sealed class ModuleHttpContext
{
    private readonly ModuleExchange exchange;
    private int started;
    internal bool Started => Volatile.Read(ref started) != 0;
    public ModuleHttpRequest Request { get; }
    public Stream Body => Request.IsWebSocket ? Stream.Null : exchange.Input;
    internal ModuleHttpContext(ModuleHttpRequest request, ModuleExchange exchange)
    {
        Request = request;
        this.exchange = exchange;
    }

    /// <summary>Start a response once and write the application body to the returned stream.</summary>
    public async Task<Stream> StartAsync(int statusCode, IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken token = default)
    {
        var response = new ModuleHttpResponse { StatusCode = statusCode };
        if (headers != null) foreach (var header in headers) response.Headers.Add(header.Key, header.Value);
        ModuleHttpBridge.Validate(response, Request.IsWebSocket);
        byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(response);
        if (metadata.Length > ModuleHttpBridge.MaxHead) throw new InvalidDataException("Response metadata too large.");
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("Response already started.");
        byte[] prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, metadata.Length);
        await exchange.Output.WriteAsync(prefix, 0, prefix.Length, token).ConfigureAwait(false);
        await exchange.Output.WriteAsync(metadata, 0, metadata.Length, token).ConfigureAwait(false);
        return exchange.Output;
    }

    /// <summary>Accept a host-validated WebSocket. The host owns the HTTP handshake and the upgrade headers.</summary>
    public async Task<WebSocket> AcceptWebSocketAsync(CancellationToken token = default)
    {
        if (!Request.IsWebSocket) throw new InvalidOperationException("Expected a WebSocket request.");
        var output = await StartAsync(101, token: token).ConfigureAwait(false);
        return WebSocket.CreateFromStream(new ModuleHttpBridge.Duplex(exchange.Input, output), true, null, TimeSpan.FromSeconds(30));
    }
}

/// <summary>Bounded metadata followed by duplex, backpressured binary streams. The adapter must validate the
/// request origin and WebSocket handshake before dispatch. The host owns both network streams.</summary>
public static class ModuleHttpBridge
{
    internal const int MaxHead = 16384;
    private static readonly HashSet<string> Incoming = new(StringComparer.OrdinalIgnoreCase)
        { "Accept", "Accept-Language", "Content-Type", "Content-Length", "Content-Range", "Range", "If-Match", "If-None-Match", "If-Modified-Since" };
    private static readonly HashSet<string> QueryFields = new(StringComparer.OrdinalIgnoreCase)
        { "page", "limit", "offset", "sort", "order", "filter", "format", "before", "after" };
    private static readonly HashSet<string> Outgoing = new(StringComparer.OrdinalIgnoreCase)
        { "Content-Type", "Content-Encoding", "Content-Range", "Accept-Ranges", "ETag", "Last-Modified", "Retry-After", "Content-Disposition" };

    public static bool AllowsHeader(string name) => Incoming.Contains(name);
    public static bool AllowsQuery(string name) => QueryFields.Contains(name);

    private static Dictionary<string, string> Checked(Dictionary<string, string> fields, HashSet<string> allow, bool header)
    {
        if (fields == null || fields.Count > allow.Count) throw new InvalidDataException("Invalid metadata.");
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in fields)
        {
            if (!allow.Contains(item.Key) || item.Value == null || item.Value.Length > 4096 ||
                item.Value.Any(c => char.IsControl(c) || (header && c > 126)) || !result.TryAdd(item.Key, item.Value))
                throw new InvalidDataException("Rejected HTTP field.");
        }
        return result;
    }

    internal static void Validate(ModuleHttpRequest request)
    {
        if (request.Method is not ("GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "OPTIONS")
            || (request.IsWebSocket && request.Method != "GET") || request.Path == null || request.Path.Length > 8192 ||
            request.Principal?.Length > 512 || request.Principal?.Any(char.IsControl) == true)
            throw new InvalidDataException("Invalid HTTP metadata.");
        WebsiteHost.ValidatePath(request.Path);
        request.Headers = Checked(request.Headers, Incoming, true);
        request.Query = Checked(request.Query, QueryFields, false);
    }

    internal static void Validate(ModuleHttpResponse response, bool websocket)
    {
        if (response.StatusCode == 101)
        {
            if (!websocket || response.Headers == null || response.Headers.Count != 0)
                throw new InvalidDataException("Invalid upgrade response.");
        }
        else if (response.StatusCode < 200 || response.StatusCode > 599)
            throw new InvalidDataException("Invalid response status.");
        response.Headers = Checked(response.Headers, Outgoing, true);
    }

    /// <summary>The callback receives a validated response and returns a body stream, or a duplex network
    /// stream for status 101. The module cannot set cookies, redirect the request or set transport headers.</summary>
    public static async Task DispatchAsync(IWebsiteModule module, ModuleHttpRequest request, Stream body,
        Func<ModuleHttpResponse, CancellationToken, Task<Stream>> beginResponse, CancellationToken token = default)
    {
        Validate(request);
        byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(request);
        if (metadata.Length > 65536) throw new InvalidDataException("Request metadata too large.");
        var response = new Reply(request, beginResponse);
        var source = request.IsWebSocket ? new Duplex(response, null) : body;
        await module.DispatchAsync(new ModuleExchange(metadata, source, response), token).ConfigureAwait(false);
        if (!response.Started) throw new InvalidDataException("Missing or truncated HTTP response.");
    }

    internal abstract class NonSeeking : Stream
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count)
            => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
            => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
            => WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
    }

    internal sealed class Duplex : NonSeeking
    {
        private readonly Stream input;
        private readonly Stream? output;
        internal Duplex(Stream input, Stream? output) { this.input = input; this.output = output; }
        public override bool CanRead => true;
        public override bool CanWrite => output != null;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
            => input.ReadAsync(buffer, token);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
            => (output ?? throw new NotSupportedException()).WriteAsync(buffer, token);
        public override void Flush() => output?.Flush();
        public override Task FlushAsync(CancellationToken token) => output?.FlushAsync(token) ?? Task.CompletedTask;
    }

    private sealed class Reply : NonSeeking
    {
        private readonly Func<ModuleHttpResponse, CancellationToken, Task<Stream>> start;
        private readonly ModuleHttpRequest request;
        private readonly TaskCompletionSource<Stream> upgrade = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Stream? destination;
        private byte[] buffer = new byte[4];
        private int received;
        private bool readingHead;
        internal Reply(ModuleHttpRequest request, Func<ModuleHttpResponse, CancellationToken, Task<Stream>> start)
        {
            this.start = start;
            this.request = request;
        }
        public override bool CanRead => request.IsWebSocket;
        public override bool CanWrite => true;
        internal bool Started => destination != null;

        public override async ValueTask<int> ReadAsync(Memory<byte> bytes, CancellationToken token = default)
        {
            if (!request.IsWebSocket) throw new NotSupportedException();
            if (!upgrade.Task.IsCompleted)
            {
                using var cancel = token.Register(() => upgrade.TrySetCanceled());
                await upgrade.Task.ConfigureAwait(false);
            }
            var duplex = await upgrade.Task.ConfigureAwait(false);
            return await duplex.ReadAsync(bytes, token).ConfigureAwait(false);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
        {
            while (!bytes.IsEmpty)
            {
                if (destination != null)
                {
                    await destination.WriteAsync(bytes, token).ConfigureAwait(false);
                    return;
                }
                int count = Math.Min(bytes.Length, buffer.Length - received);
                bytes.Slice(0, count).CopyTo(buffer.AsMemory(received));
                bytes = bytes.Slice(count);
                received += count;
                if (received < buffer.Length) continue;
                if (!readingHead)
                {
                    int length = BinaryPrimitives.ReadInt32LittleEndian(buffer);
                    if (length <= 0 || length > MaxHead) throw new InvalidDataException("Invalid response metadata length.");
                    readingHead = true;
                    received = 0;
                    buffer = new byte[length];
                    continue;
                }

                var response = JsonSerializer.Deserialize<ModuleHttpResponse>(buffer)
                    ?? throw new InvalidDataException("Invalid response metadata.");
                Validate(response, request.IsWebSocket);
                var sink = await start(response, token).ConfigureAwait(false);
                if (response.StatusCode == 101)
                {
                    if (!sink.CanRead || !sink.CanWrite) throw new InvalidOperationException("Expected duplex stream.");
                    upgrade.TrySetResult(sink);
                }
                else if (request.IsWebSocket) upgrade.TrySetResult(Stream.Null);
                destination = request.Method == "HEAD" || response.StatusCode is 204 or 205 or 304 ? Stream.Null : sink;
            }
        }
    }
}
