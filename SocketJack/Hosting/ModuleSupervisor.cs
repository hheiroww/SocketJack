#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SocketJack.Hosting;

/// <summary>Owns one mount's active module and any draining versions. Publication and rollback
/// are privileged operations. The owning host must authorize them and verify immutable release
/// files before starting a worker. A factory must be able to recreate its exact release.</summary>
public sealed class ModuleSupervisor : IDisposable
{
    private sealed class Release
    {
        internal readonly string Id;
        internal readonly Func<CancellationToken, Task<IWebsiteModule>> Start;
        internal Release(string id, Func<CancellationToken, Task<IWebsiteModule>> start) { Id = id; Start = start; }
    }

    private sealed class Generation
    {
        internal readonly Release Release;
        internal readonly IWebsiteModule Module;
        internal int References;
        internal Generation(Release release, IWebsiteModule module) { Release = release; Module = module; }
    }

    private readonly SemaphoreSlim publish = new(1, 1);
    private readonly object gate = new();
    private readonly Dictionary<string, Generation> sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Generation> live = new(StringComparer.Ordinal);
    private Generation? active;
    private Release? previous;
    private bool closed;
    private bool enabled = true;
    private readonly CancellationTokenSource shutdown = new();

    internal ModuleSupervisor(string siteId, string domain, int port, string pathPrefix, int maxGenerations)
    {
        if (string.IsNullOrWhiteSpace(siteId)) throw new ArgumentException("Expected site identifier.", nameof(siteId));
        if (maxGenerations < 2) throw new ArgumentOutOfRangeException(nameof(maxGenerations));
        SiteId = siteId;
        Domain = domain;
        Port = port;
        PathPrefix = pathPrefix;
        MaxGenerations = maxGenerations;
    }

    public string SiteId { get; }
    public string Domain { get; }
    public int Port { get; }
    public string PathPrefix { get; }
    public int MaxGenerations { get; }
    public int LiveGenerations { get { lock (gate) return live.Count; } }
    public string? ActiveRelease { get { lock (gate) return active?.Release.Id; } }
    public string? PreviousRelease { get { lock (gate) return previous?.Id; } }
    public bool Enabled
    {
        get { lock (gate) return enabled; }
        set { lock (gate) { CheckOpen(); enabled = value; } }
    }

    /// <summary>Optionally supply an authenticated, host-owned session identifier. Never use a caller's
    /// unvalidated cookie or header here. Balance every session with EndSession at disconnect or expiry.</summary>
    public ModuleLease Acquire(string? sessionId = null)
    {
        lock (gate)
        {
            CheckOpen();
            if (!enabled || active == null) throw new InvalidOperationException("The website is unavailable.");
            var owner = active;
            if (sessionId != null)
            {
                if (sessionId.Length == 0 || sessionId.Length > 512) throw new ArgumentException("Invalid session ID.", nameof(sessionId));
                if (sessions.TryGetValue(sessionId, out var pinned)) owner = pinned;
                else
                {
                    sessions.Add(sessionId, owner);
                    owner.References++;
                }
            }
            owner.References++;
            return new ModuleLease(owner.Release.Id, owner.Module, () => ReleaseLease(owner));
        }
    }

    public void EndSession(string sessionId)
    {
        Generation? owner;
        lock (gate)
        {
            if (!sessions.TryGetValue(sessionId, out owner)) return;
            sessions.Remove(sessionId);
        }
        ReleaseLease(owner);
    }

    private void ReleaseLease(Generation owner)
    {
        lock (gate)
        {
            if (--owner.References != 0 || active == owner) return;
            live.Remove(owner.Release.Id);
        }
        Retire(owner.Module);
    }

    private void CheckOpen()
    {
        if (closed) throw new ObjectDisposedException(nameof(ModuleSupervisor));
    }

    /// <summary>Called for a failed retirement. A cleanup error cannot invalidate an already committed switch.</summary>
    public event Action<Exception>? RetirementFailed;

    private void Retire(IWebsiteModule worker)
    {
        try { worker.Dispose(); }
        catch (Exception error)
        {
            try { RetirementFailed?.Invoke(error); }
            catch (Exception) { /* Observers cannot veto a release. */ }
        }
    }

    /// <summary>Prepare and probe a candidate before atomically changing traffic. Null expectedActive is
    /// valid only for the first activation. The optional final guard runs under the publishing gate
    /// without blocking traffic. Recheck approval and persist the activation atomically in this callback.</summary>
    public Task ActivateAsync(string releaseId, Func<CancellationToken, Task<IWebsiteModule>> factory,
        string? expectedActive, CancellationToken token = default, Func<bool>? stillApproved = null)
    {
        if (string.IsNullOrWhiteSpace(releaseId)) throw new ArgumentException("Expected release identifier.", nameof(releaseId));
        return SwitchAsync(new Release(releaseId, factory ?? throw new ArgumentNullException(nameof(factory))),
            expectedActive, token, stillApproved);
    }

    /// <summary>Restore the last healthy release, reusing its worker when a live session still pins it.</summary>
    public Task RollbackAsync(string expectedActive, CancellationToken token = default, Func<bool>? stillApproved = null)
        => SwitchAsync(null, expectedActive, token, stillApproved);

    private async Task SwitchAsync(Release? requested, string? expected, CancellationToken token, Func<bool>? guard)
    {
        await publish.WaitAsync(token).ConfigureAwait(false);
        Generation? candidate = null;
        bool pinned = false;
        bool installed = false;
        try
        {
            Release target;
            lock (gate)
            {
                CheckOpen();
                if (expected != active?.Release.Id) throw new InvalidOperationException("Stale active release.");
                target = requested ?? previous ?? throw new InvalidOperationException("No previous release.");
                if (target.Id == expected) return;
                if (live.TryGetValue(target.Id, out var draining))
                {
                    if (requested != null) throw new InvalidOperationException("Release is still draining. Use rollback.");
                    candidate = draining;
                    candidate.References++;
                    pinned = true;
                }
                else if (live.Count >= MaxGenerations)
                    throw new InvalidOperationException("Live sessions occupy all generation slots.");
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, shutdown.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var ct = deadline.Token;
            ct.ThrowIfCancellationRequested();
            if (candidate == null)
            {
                var start = Task.Run(() => target.Start(ct), ct);
                try { candidate = new Generation(target, await WaitAsync(start, ct).ConfigureAwait(false)); }
                catch
                {
                    _ = start.ContinueWith(t =>
                    {
                        if (t.Status == TaskStatus.RanToCompletion) Retire(t.Result);
                        else _ = t.Exception;
                    }, TaskScheduler.Default);
                    throw;
                }
            }
            var worker = candidate.Module;
            var probe = Task.Run(() => worker.ReadyAsync(ct), ct);
            if (!await WaitAsync(probe, ct).ConfigureAwait(false)) throw new InvalidOperationException("Module failed readiness.");
            ct.ThrowIfCancellationRequested();
            if (guard != null && !guard()) throw new InvalidOperationException("Release approval changed.");
            // Guard success is the authoritative commit. Don't lose it in a cancellation race.
            Generation? retiring;
            lock (gate)
            {
                CheckOpen();
                retiring = active;
                previous = retiring?.Release;
                if (!pinned) live.Add(target.Id, candidate);
                active = candidate;
                installed = true;
                if (retiring != null && retiring.References == 0) live.Remove(retiring.Release.Id);
                else retiring = null;
            }
            if (retiring != null) Retire(retiring.Module);
        }
        finally
        {
            if (candidate != null)
            {
                if (pinned) ReleaseLease(candidate);
                else if (!installed) Retire(candidate.Module);
            }
            publish.Release();
        }
    }

    private static async Task<T> WaitAsync<T>(Task<T> task, CancellationToken token)
    {
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => stopped.TrySetResult(true));
        if (await Task.WhenAny(task, stopped.Task).ConfigureAwait(false) != task)
        {
            _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            token.ThrowIfCancellationRequested();
        }
        return await task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        var retiring = new List<Generation>();
        lock (gate)
        {
            if (closed) return;
            closed = true;
            enabled = false;
            active = null;
            previous = null;
            foreach (var owner in sessions.Values) owner.References--;
            sessions.Clear();
            foreach (var owner in live.Values)
                if (owner.References == 0) retiring.Add(owner);
            foreach (var owner in retiring) live.Remove(owner.Release.Id);
        }
        shutdown.Cancel();
        foreach (var owner in retiring) Retire(owner.Module);
    }
}
