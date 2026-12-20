#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SocketJack.Hosting;

/// <summary>Logical identifiers only. Never interpret these values as executable names or paths.</summary>
public sealed class ModuleRelease
{
    public ModuleRelease(string siteId, string releaseId)
    {
        SiteId = !string.IsNullOrWhiteSpace(siteId) ? siteId : throw new ArgumentException(nameof(siteId));
        ReleaseId = !string.IsNullOrWhiteSpace(releaseId) ? releaseId : throw new ArgumentException(nameof(releaseId));
    }
    public string SiteId { get; }
    public string ReleaseId { get; }
}

/// <summary>Trusted host boundary. Resolve a pinned release, verify its files, launch with a restricted
/// site identity and pass only its two private pipe handles. Refuse launch if isolation is unavailable.
/// Never run an untrusted module under the identity of the host, builder or publishing authority.</summary>
public interface IModuleWorkerLauncher
{
    IModuleWorkerProcess Launch(ModuleRelease release);
}

/// <summary>Dedicated inherited anonymous pipes, for example redirected binary standard input and output.
/// Hold the process and its job until disposal. Dispose must terminate the job and unblock pending I/O.</summary>
public interface IModuleWorkerProcess : IDisposable
{
    Stream ToWorker { get; }
    Stream FromWorker { get; }
}

/// <summary>Multiplexed, flow-controlled streaming between the host and one isolated worker version.
/// The pipe handles are capabilities, with no named endpoint, loopback listener or reusable credential.
/// Use stderr for logs. The application protocol owns header validation and exchange authorization.</summary>
public sealed class ModulePipeWorker : IWebsiteModule
{
    private readonly IModuleWorkerProcess process;
    private readonly Peer peer;
    private int disposed;

    public ModulePipeWorker(IModuleWorkerLauncher launcher, ModuleRelease release, int maxConcurrent = 64)
    {
        if (launcher == null) throw new ArgumentNullException(nameof(launcher));
        process = launcher.Launch(release ?? throw new ArgumentNullException(nameof(release)));
        try
        {
            peer = new Peer(null, process.FromWorker, process.ToWorker, maxConcurrent);
            // The pipe loop reports transport loss to every exchange. Always observe its fault too.
            _ = Task.Run(peer.RunAsync).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        catch { process.Dispose(); throw; }
    }

    public async Task<bool> ReadyAsync(CancellationToken token)
    {
        try
        {
            await peer.CallAsync(null, token).ConfigureAwait(false);
            return true;
        }
        catch (IOException) { return false; }
    }

    public Task DispatchAsync(ModuleExchange exchange, CancellationToken token)
        => peer.CallAsync(exchange ?? throw new ArgumentNullException(nameof(exchange)), token);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { process.Dispose(); }
        finally { peer.Stop(); }
    }

    /// <summary>Run the worker side in its dedicated process. This consumes the two streams.
    /// The entry point owns the lifetime of the supplied module.</summary>
    public static async Task ServeAsync(IWebsiteModule module, Stream fromHost, Stream toHost,
        CancellationToken token = default, int maxConcurrent = 64)
    {
        var server = new Peer(module ?? throw new ArgumentNullException(nameof(module)), fromHost, toHost, maxConcurrent);
        using var registration = token.Register(server.Stop);
        try { await server.RunAsync().ConfigureAwait(false); }
        catch (Exception ex) when (token.IsCancellationRequested &&
            (ex is OperationCanceledException || ex is ObjectDisposedException || ex is IOException)) { }
    }

    private enum Kind : byte { Open = 1, Probe, Data, Ack, End, Error, Cancel }
    private const int MaxChunk = 16384;
    private const int MaxMetadata = 65536;
    private static readonly byte[] Empty = Array.Empty<byte>();

    private sealed class Peer
    {
        private readonly Stream input;
        private readonly Stream output;
        private readonly IWebsiteModule? worker;
        private readonly int limit;
        private readonly Dictionary<int, Call> calls = new();
        private readonly CancellationTokenSource stop = new();
        private readonly SemaphoreSlim send = new(1, 1);
        private int nextId;
        private bool closed;

        internal Peer(IWebsiteModule? worker, Stream input, Stream output, int limit)
        {
            if (limit <= 0 || limit > 4096) throw new ArgumentOutOfRangeException(nameof(limit));
            if (!input.CanRead || !output.CanWrite) throw new ArgumentException("Expected readable and writable pipes.");
            this.worker = worker;
            this.input = input;
            this.output = output;
            this.limit = limit;
        }

        internal void Stop()
        {
            lock (calls)
            {
                if (closed) return;
                closed = true;
            }
            try { stop.Cancel(); }
            finally
            {
                try { input.Dispose(); }
                finally { output.Dispose(); }
            }
        }

        internal async Task RunAsync()
        {
            try
            {
                var header = new byte[13];
                while (!stop.IsCancellationRequested)
                {
                    if (!await FillAsync(header).ConfigureAwait(false)) return;
                    if (BinaryPrimitives.ReadInt32LittleEndian(header) != 0x314d4a53)
                        throw new InvalidDataException("Unexpected module protocol version.");
                    int id = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
                    Kind kind = (Kind)header[8];
                    int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(9));
                    if (id <= 0 || length < 0 || (kind == Kind.Open ? length > MaxMetadata :
                        kind == Kind.Data ? length == 0 || length > MaxChunk : length != 0))
                        throw new InvalidDataException("Invalid module frame.");
                    byte[] bytes = length > 0 ? new byte[length] : Empty;
                    if (length > 0 && !await FillAsync(bytes).ConfigureAwait(false)) throw new EndOfStreamException();
                    if (worker != null && (kind == Kind.Open || kind == Kind.Probe))
                    {
                        Call? inbound = null;
                        lock (calls)
                        {
                            if (closed) return;
                            if (calls.ContainsKey(id)) throw new InvalidDataException("Duplicate worker exchange.");
                            if (calls.Count < limit) calls.Add(id, inbound = new Call(this, id, stop.Token));
                        }
                        // A cancelled operation can still be unwinding. Decline the extra request
                        // without interrupting any other streams already using this connection.
                        if (inbound == null)
                        {
                            await SendAsync(id, Kind.Error, Empty).ConfigureAwait(false);
                            continue;
                        }
                        _ = Task.Run(() => HandleAsync(inbound, bytes, kind == Kind.Probe));
                        continue;
                    }
                    Call? call;
                    lock (calls) calls.TryGetValue(id, out call);
                    if (call == null) continue; // a final in-flight frame after local cancellation
                    switch (kind)
                    {
                        case Kind.Ack: call.Acknowledge(); break;
                        case Kind.Data: call.Receive(bytes); break;
                        case Kind.End: call.Receive(Empty); break;
                        case Kind.Error when worker == null: call.Receive(null); break;
                        case Kind.Cancel when worker != null: call.Cancel(); break;
                        default: throw new InvalidDataException("Unexpected module message.");
                    }
                }
            }
            finally { Stop(); }
        }

        private async Task<bool> FillAsync(byte[] buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int count = await input.ReadAsync(buffer, offset, buffer.Length - offset, stop.Token).ConfigureAwait(false);
                if (count == 0)
                {
                    if (offset != 0) throw new EndOfStreamException();
                    return false;
                }
                offset += count;
            }
            return true;
        }

        internal async Task SendAsync(int id, Kind kind, ReadOnlyMemory<byte> bytes)
        {
            await send.WaitAsync(stop.Token).ConfigureAwait(false);
            try
            {
                var header = new byte[13];
                BinaryPrimitives.WriteInt32LittleEndian(header, 0x314d4a53); // SJM1
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), id);
                header[8] = (byte)kind;
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(9), bytes.Length);
                // Never cancel a partial frame on behalf of one request.
                await output.WriteAsync(header, 0, header.Length, stop.Token).ConfigureAwait(false);
                if (!bytes.IsEmpty) await output.WriteAsync(bytes, stop.Token).ConfigureAwait(false);
                await output.FlushAsync(stop.Token).ConfigureAwait(false);
            }
            catch { Stop(); throw; }
            finally { send.Release(); }
        }

        private async Task HandleAsync(Call call, byte[] metadata, bool probe)
        {
            Kind result = Kind.Error;
            try
            {
                if (probe)
                {
                    if (await worker!.ReadyAsync(call.Token).ConfigureAwait(false)) result = Kind.End;
                }
                else
                {
                    await worker!.DispatchAsync(new ModuleExchange(metadata, call.Input, call.Output), call.Token).ConfigureAwait(false);
                    result = Kind.End;
                }
            }
            catch (Exception) { /* Never send worker stack traces or secrets over the application transport. */ }
            finally
            {
                lock (calls) calls.Remove(call.Id);
                try { await SendAsync(call.Id, result, Empty).ConfigureAwait(false); }
                catch (Exception) { Stop(); }
                finally { call.Dispose(); }
            }
        }

        internal async Task CallAsync(ModuleExchange? exchange, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (exchange != null && exchange.Metadata.Length > MaxMetadata) throw new ArgumentException("Module metadata exceeds 64 KiB.");
            Call call;
            lock (calls)
            {
                if (closed) throw new IOException("Worker is unavailable.");
                if (calls.Count >= limit) throw new IOException("Worker is at capacity.");
                int id = checked(++nextId);
                calls.Add(id, call = new Call(this, id, stop.Token));
            }
            using var cancel = token.Register(call.Cancel);
            Task? upload = null;
            Task? download = null;
            try
            {
                await SendAsync(call.Id, exchange == null ? Kind.Probe : Kind.Open, exchange?.Metadata ?? Empty).ConfigureAwait(false);
                download = call.Input.CopyToAsync(exchange?.Output ?? Stream.Null, MaxChunk, call.Token);
                if (exchange != null)
                {
                    upload = UploadAsync(call, exchange.Input);
                    if (await Task.WhenAny(upload, download).ConfigureAwait(false) == upload)
                        await upload.ConfigureAwait(false);
                }
                await download.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && stop.IsCancellationRequested)
            {
                throw new IOException("Worker connection was lost.");
            }
            finally
            {
                lock (calls) calls.Remove(call.Id);
                call.Cancel();
                if (!call.RemoteEnded && !stop.IsCancellationRequested)
                {
                    try { await SendAsync(call.Id, Kind.Cancel, Empty).ConfigureAwait(false); }
                    catch (Exception) { Stop(); }
                }
                // Return stream ownership only after both copies have actually finished.
                if (upload != null) await FinishAsync(upload).ConfigureAwait(false);
                if (download != null) await FinishAsync(download).ConfigureAwait(false);
                call.Dispose();
            }
        }

        private static async Task FinishAsync(Task task)
        {
            try { await task.ConfigureAwait(false); }
            catch (Exception) { /* The first failure is propagated by CallAsync. */ }
        }

        private async Task UploadAsync(Call call, Stream source)
        {
            await source.CopyToAsync(call.Output, MaxChunk, call.Token).ConfigureAwait(false);
            await SendAsync(call.Id, Kind.End, Empty).ConfigureAwait(false);
        }
    }

    // A single outstanding chunk in each direction gives every exchange independent backpressure.
    // The shared reader never waits for a slow consumer to read a body or write a response.
    private sealed class Call : IDisposable
    {
        private readonly CancellationTokenSource source;
        private readonly SemaphoreSlim arrived = new(0, 1);
        private readonly SemaphoreSlim credit = new(0, 1);
        private byte[]? pending;
        private bool hasPending;
        private bool awaitingAck;
        private int position;
        private readonly object gate = new();
        private readonly Peer peer;
        internal readonly int Id;
        internal readonly Stream Input;
        internal readonly Stream Output;
        internal readonly CancellationToken Token;
        internal volatile bool RemoteEnded;

        internal Call(Peer peer, int id, CancellationToken lifetime)
        {
            this.peer = peer;
            Id = id;
            source = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            Token = source.Token;
            Input = new Direction(this, true);
            Output = new Direction(this, false);
        }

        internal void Acknowledge()
        {
            lock (gate)
            {
                if (!awaitingAck) throw new InvalidDataException("Unexpected stream acknowledgement.");
                awaitingAck = false;
                credit.Release();
            }
        }

        internal void Receive(byte[]? data)
        {
            lock (gate)
            {
                if (hasPending || RemoteEnded) throw new InvalidDataException("Stream exceeded its window.");
                if (data == null || data.Length == 0) RemoteEnded = true;
                pending = data;
                hasPending = true;
                arrived.Release();
            }
        }

        internal void Cancel()
        {
            try { source.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose() { Cancel(); source.Dispose(); }

        private async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
        {
            if (buffer.Length == 0) return 0;
            using var ct = CancellationTokenSource.CreateLinkedTokenSource(token, Token);
            await arrived.WaitAsync(ct.Token).ConfigureAwait(false);
            int count;
            lock (gate)
            {
                if (pending == null) throw new IOException("Module rejected the exchange.");
                if (pending.Length == 0) { arrived.Release(); return 0; }
                count = Math.Min(pending.Length - position, buffer.Length);
                pending.AsMemory(position, count).CopyTo(buffer);
                position += count;
                if (position < pending.Length)
                {
                    arrived.Release();
                    return count;
                }
                pending = null;
                position = 0;
                hasPending = false;
            }
            await peer.SendAsync(Id, Kind.Ack, Empty).ConfigureAwait(false);
            return count;
        }

        private async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token)
        {
            using var ct = CancellationTokenSource.CreateLinkedTokenSource(token, Token);
            while (!buffer.IsEmpty)
            {
                ct.Token.ThrowIfCancellationRequested();
                var chunk = buffer.Slice(0, Math.Min(MaxChunk, buffer.Length));
                lock (gate)
                {
                    if (awaitingAck) throw new InvalidOperationException("Concurrent writes on one exchange are unsupported.");
                    awaitingAck = true;
                }
                await peer.SendAsync(Id, Kind.Data, chunk).ConfigureAwait(false);
                await credit.WaitAsync(ct.Token).ConfigureAwait(false);
                buffer = buffer.Slice(chunk.Length);
            }
        }

        private sealed class Direction : Stream
        {
            private readonly Call call;
            internal Direction(Call call, bool read) { this.call = call; CanRead = read; }
            public override bool CanRead { get; }
            public override bool CanWrite => !CanRead;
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
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
                => CanRead ? call.ReadAsync(buffer, token) : throw new NotSupportedException();
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
                => CanWrite ? call.WriteAsync(buffer, token) : throw new NotSupportedException();
        }
    }
}
