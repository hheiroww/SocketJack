#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SocketJack.Hosting;

/// <summary>Routes requests from existing listeners. The caller supplies a verified domain, actual
/// listener port and the canonical decoded path used for authorization. Query strings are excluded.</summary>
public sealed class WebsiteHost : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<(string, int), List<ModuleSupervisor>> bindings = new();
    private readonly HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
    private bool closed;

    /// <summary>Register one mount. A disabled or unready mount reserves its route and never falls back to a parent.</summary>
    public ModuleSupervisor Register(string siteId, string domain, int port, string pathPrefix = "/", int maxGenerations = 4)
    {
        var key = Key(domain, port);
        ValidatePath(pathPrefix);
        if (pathPrefix.Length > 1) pathPrefix = pathPrefix.TrimEnd('/');
        var site = new ModuleSupervisor(siteId, key.Item1, port, pathPrefix, maxGenerations);
        lock (gate)
        {
            if (closed) throw new ObjectDisposedException(nameof(WebsiteHost));
            if (!bindings.TryGetValue(key, out var sites))
                bindings.Add(key, sites = new List<ModuleSupervisor>());
            if (sites.Any(s => StringComparer.OrdinalIgnoreCase.Equals(pathPrefix, s.PathPrefix)) || !ids.Add(siteId))
                throw new InvalidOperationException("The site identifier or mount is already registered.");
            sites.Add(site);
            sites.Sort((x, y) => y.PathPrefix.Length.CompareTo(x.PathPrefix.Length));
            return site;
        }
    }

    /// <summary>Match exact IDN domain and port followed by the longest whole path prefix.</summary>
    public ModuleSupervisor? Resolve(string domain, int port, string path)
    {
        var key = Key(domain, port);
        ValidatePath(path);
        lock (gate)
        {
            if (closed) throw new ObjectDisposedException(nameof(WebsiteHost));
            if (!bindings.TryGetValue(key, out var sites)) return null;
            foreach (var site in sites)
            {
                var prefix = site.PathPrefix;
                if (prefix == "/" || (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    (path.Length == prefix.Length || path[prefix.Length] == '/'))) return site;
            }
            return null;
        }
    }

    public IReadOnlyList<ModuleSupervisor> Sites
    {
        get { lock (gate) return bindings.Values.SelectMany(entries => entries).ToArray(); }
    }

    private static (string, int) Key(string domain, int port)
    {
        if (port < 1 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (string.IsNullOrWhiteSpace(domain)) throw new ArgumentException("Expected a domain.", nameof(domain));
        string host = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(domain).ToLowerInvariant();
        if (host.EndsWith(".", StringComparison.Ordinal)) host = host.Substring(0, host.Length - 1);
        if (host.Length == 0 || host.Length > 253 || host.Contains("..") || host.EndsWith(".", StringComparison.Ordinal))
            throw new ArgumentException("Expected a domain without a port.", nameof(domain));
        return (host, port);
    }

    internal static void ValidatePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/' || path.Contains("//") ||
            path.Any(c => c == '\\' || c == '?' || c == '#' || c == '%' || char.IsControl(c)) ||
            path.Split('/').Any(part => part == "." || part == ".."))
            throw new ArgumentException("A canonical site path is required.", nameof(path));
    }

    /// <summary>Refuse new leases and let outstanding exchanges complete before disposing workers.</summary>
    public void Dispose()
    {
        lock (gate) closed = true;
        foreach (var site in Sites) site.Dispose();
    }
}

/// <summary>Transport-neutral duplex request. Host and worker agree on a versioned metadata format.
/// The caller owns all streams and must support cancellation for long-lived exchanges.</summary>
public sealed class ModuleExchange
{
    public ModuleExchange(byte[] metadata, Stream input, Stream output)
    {
        Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        Input = input ?? throw new ArgumentNullException(nameof(input));
        Output = output ?? throw new ArgumentNullException(nameof(output));
    }

    public byte[] Metadata { get; }
    public Stream Input { get; }
    public Stream Output { get; }
}

/// <summary>One version of an application. Readiness checks must have no persistent side effects.</summary>
public interface IWebsiteModule : IDisposable
{
    Task<bool> ReadyAsync(CancellationToken token);
    Task DispatchAsync(ModuleExchange exchange, CancellationToken token);
}

/// <summary>A pinned version. Hold through the entire request, including upgrades and streaming responses.</summary>
public sealed class ModuleLease : IDisposable
{
    private Action? release;
    private readonly IWebsiteModule module;

    internal ModuleLease(string releaseId, IWebsiteModule module, Action release)
    {
        ReleaseId = releaseId;
        this.module = module;
        this.release = release;
    }

    public string ReleaseId { get; }
    public IWebsiteModule Module => Volatile.Read(ref release) != null ? module : throw new ObjectDisposedException(nameof(ModuleLease));
    public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
}
