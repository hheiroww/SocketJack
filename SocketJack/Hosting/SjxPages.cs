#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SocketJack.Hosting;

/// <summary>Returned only by the host's current authorization policy. A null result denies access.</summary>
public sealed class SjxIdentity
{
    public static SjxIdentity Anonymous { get; } = new SjxIdentity();
    private SjxIdentity() { AccountId = ScopeRevision = ""; }
    public SjxIdentity(string accountId, string scopeRevision)
    {
        if (!Valid(accountId) || !Valid(scopeRevision)) throw new ArgumentException("Use stable account and authorization revisions.");
        AccountId = accountId;
        ScopeRevision = scopeRevision;
    }
    internal static bool Valid(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 512 && !value.Any(char.IsControl);
    public string AccountId { get; }
    public string ScopeRevision { get; }
    public bool IsAuthenticated => AccountId.Length != 0;
}

/// <summary>Available only to compiled handlers. Credential is a transient host handle, never part of a cache row.</summary>
public sealed class SjxRenderContext
{
    internal SjxRenderContext(string credential, string route, SjxIdentity identity, string dataRevision)
    {
        Credential = credential;
        Route = route;
        Identity = identity;
        DataRevision = dataRevision;
    }
    public string Credential { get; }
    public string Route { get; }
    public SjxIdentity Identity { get; }
    public string DataRevision { get; }
}

public sealed class SjxSource
{
    internal SjxSource(string source)
    {
        Source = source;
        using var sha = SHA256.Create();
        var bytes = new UTF8Encoding(false, true).GetBytes(source);
        Revision = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }
    public string Source { get; }
    public string Revision { get; }
}

// Snapshots passed to the database never change after publication.
internal sealed class SjxCacheRow
{
    public string AccountId { get; set; } = "";
    public string ScopeRevision { get; set; } = "";
    public string Route { get; set; } = "";
    public string SourceRevision { get; set; } = "";
    public string DataRevision { get; set; } = "";
    public string Html { get; set; } = "";
    public DateTimeOffset StoredUtc { get; set; }
    public DateTimeOffset ExpiresUtc { get; set; }
}

/// <summary>
/// One trusted site per instance. Register compiled handlers, then install reviewed template text.
/// Only the host supplies account and data revisions. Never use a client-selected revision.
/// </summary>
public sealed class SjxPages
{
    private const int MaxSource = 1024 * 1024, MaxOutput = 2 * 1024 * 1024;
    private readonly object gate = new object();
    private readonly Func<string,bool> administrator;
    private readonly Func<string,string,SjxIdentity?> authorize;
    private readonly Dictionary<string,Func<SjxRenderContext,CancellationToken,Task<string?>>> handlers = new();
    private readonly Dictionary<string,Page> pages = new();
    private readonly HashSet<Pending> pending = new();
    private readonly Dictionary<(string, string, string, string, string),LinkedListNode<SjxCacheRow>> cache = new();
    private readonly LinkedList<SjxCacheRow> recent = new();
    private readonly SjxDatabaseCache? database;
    private readonly TimeSpan lifetime;
    private readonly int capacity;
    private long used;

    public SjxPages(Func<string,bool> isAdministrator, Func<string,string,SjxIdentity?> authorize,
        TimeSpan? cacheLifetime = null, int maxCacheBytes = 4 * 1024 * 1024, SjxDatabaseCache? database = null)
    {
        administrator = isAdministrator ?? throw new ArgumentNullException(nameof(isAdministrator));
        this.authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
        lifetime = cacheLifetime ?? TimeSpan.FromMinutes(1);
        if (lifetime < TimeSpan.Zero || lifetime > TimeSpan.FromDays(365)) throw new ArgumentOutOfRangeException(nameof(cacheLifetime));
        if (maxCacheBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxCacheBytes));
        capacity = maxCacheBytes;
        this.database = database;
        if (database == null) return;
        var rows = database.Load();
        var now = DateTimeOffset.UtcNow;
        foreach (var row in rows)
        {
            if (row == null || !SjxIdentity.Valid(row.AccountId) || !SjxIdentity.Valid(row.ScopeRevision) ||
                !SjxIdentity.Valid(row.DataRevision) || row.SourceRevision?.Length != 64 ||
                row.Html == null || row.Html.Length > MaxOutput || !Fresh(row, now)) continue;
            try { CheckRoute(row.Route); } catch (ArgumentException) { continue; }
            Put(row);
        }
        if (cache.Count != rows.Length) Persist();
    }

    /// <summary>Register once during trusted application initialization. Names are case-sensitive.</summary>
    public void Register(string name, Func<SjxRenderContext,CancellationToken,Task<string?>> handler)
    {
        if (!Identifier(name)) throw new ArgumentException("A handler name is required.", nameof(name));
        if (handler == null) throw new ArgumentNullException(nameof(handler));
        lock (gate) handlers.Add(name, handler);
    }

    public void ValidateSource(string administrator, string source)
    {
        RequireAdministrator(administrator);
        Compile(source);
        RequireAdministrator(administrator);
    }

    public SjxSource ReadSource(string administrator, string route)
    {
        RequireAdministrator(administrator);
        CheckRoute(route);
        SjxSource result;
        lock (gate) result = pages[route].Source;
        RequireAdministrator(administrator);
        return result;
    }

    /// <summary>Omitting the expected revision permits creation only. A failed operation keeps the current page.</summary>
    public string ReplaceSource(string administrator, string route, string source, string? expectedRevision = null)
    {
        RequireAdministrator(administrator);
        CheckRoute(route);
        var page = Compile(source);
        RequireAdministrator(administrator);
        lock (gate)
        {
            pages.TryGetValue(route, out var prior);
            if (expectedRevision != prior?.Source.Revision) throw new InvalidOperationException("The source revision has changed.");
            if (page.Source.Revision == prior?.Source.Revision) return page.Source.Revision;
            // Keep matching persisted output when a verified source is first installed after restart.
            Invalidate(null, route, prior == null ? page.Source.Revision : null);
            pages[route] = page;
            return page.Source.Revision;
        }
    }

    /// <summary>Render using the deployed page. An empty data revision disables caching for this request.</summary>
    public async Task<string> RenderAsync(string credential, string route, string dataRevision, CancellationToken cancellationToken = default)
    {
        CheckRoute(route);
        if (credential == null) throw new ArgumentNullException(nameof(credential));
        if (dataRevision != "" && !SjxIdentity.Valid(dataRevision)) throw new ArgumentException("Invalid data revision.", nameof(dataRevision));
        cancellationToken.ThrowIfCancellationRequested();
        var user = authorize(credential, route) ?? throw new UnauthorizedAccessException();
        var active = new Pending(user.AccountId, route);
        var cacheable = user.IsAuthenticated && dataRevision.Length != 0 && capacity != 0 && lifetime > TimeSpan.Zero;
        Page page;
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            page = pages[route];
            var key = (user.AccountId, user.ScopeRevision, route, page.Source.Revision, dataRevision);
            if (cacheable && cache.TryGetValue(key, out var hit))
            {
                if (Fresh(hit.Value, DateTimeOffset.UtcNow))
                {
                    recent.Remove(hit);
                    recent.AddLast(hit);
                    return hit.Value.Html;
                }
                Drop(hit);
                Persist();
            }
            pending.Add(active);
        }
        try
        {
            var context = new SjxRenderContext(credential, route, user, dataRevision);
            var html = await page.Execute(context, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var current = authorize(credential, route);
            if (current == null || current.AccountId != user.AccountId || current.ScopeRevision != user.ScopeRevision)
                throw new UnauthorizedAccessException();
            lock (gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (active.Invalidated || pages[route] != page) throw new InvalidOperationException("The page changed during rendering.");
                if (cacheable)
                {
                    var now = DateTimeOffset.UtcNow;
                    var row = new SjxCacheRow {
                        AccountId = user.AccountId, ScopeRevision = user.ScopeRevision, Route = route,
                        SourceRevision = page.Source.Revision, DataRevision = dataRevision,
                        StoredUtc = now, ExpiresUtc = now.Add(lifetime), Html = html
                    };
                    if (Put(row)) Persist();
                }
                return html;
            }
        }
        finally { lock (gate) pending.Remove(active); }
    }

    public void InvalidateRoute(string route)
    {
        CheckRoute(route);
        lock (gate) Invalidate(null, route);
    }

    public void InvalidateUser(string accountId)
    {
        if (!SjxIdentity.Valid(accountId)) throw new ArgumentException("Choose an account.", nameof(accountId));
        lock (gate) Invalidate(accountId, null);
    }

    public void ClearCache() { lock (gate) Invalidate(null, null); }

    private void Invalidate(string? account, string? route, string? preserve = null)
    {
        bool Matches(string who, string where) => (account == null || account == who) && (route == null || route == where);
        foreach (var render in pending)
            if (Matches(render.Account, render.Route)) render.Invalidated = true;
        int before = cache.Count;
        for (var node = recent.First; node != null;)
        {
            var next = node.Next;
            var row = node.Value;
            if (Matches(row.AccountId, row.Route) && row.SourceRevision != preserve) Drop(node);
            node = next;
        }
        if (cache.Count != before) Persist();
    }

    private void Persist() => database?.Save(recent.ToArray());
    private bool Fresh(SjxCacheRow row, DateTimeOffset now) =>
        row.StoredUtc <= now && now < row.ExpiresUtc && now - row.StoredUtc < lifetime;

    private static (string, string, string, string, string) Key(SjxCacheRow row) =>
        (row.AccountId, row.ScopeRevision, row.Route, row.SourceRevision, row.DataRevision);

    private static long Cost(SjxCacheRow row) =>
        640L + 2L * (row.AccountId.Length + row.ScopeRevision.Length + row.Route.Length +
                     row.SourceRevision.Length + row.DataRevision.Length + row.Html.Length);

    private void Drop(LinkedListNode<SjxCacheRow> node)
    {
        recent.Remove(node);
        cache.Remove(Key(node.Value));
        used -= Cost(node.Value);
    }

    private bool Put(SjxCacheRow row)
    {
        long bytes = Cost(row);
        if (bytes > capacity) return false;
        var key = Key(row);
        if (cache.TryGetValue(key, out var conflict)) Drop(conflict);
        while (used + bytes > capacity) Drop(recent.First!);
        cache.Add(key, recent.AddLast(row));
        used += bytes;
        return true;
    }

    private sealed class Pending
    {
        internal readonly string Account, Route;
        internal bool Invalidated;
        internal Pending(string account, string route) { Account = account; Route = route; }
    }

    private void RequireAdministrator(string actor)
    {
        if (string.IsNullOrWhiteSpace(actor) || !administrator(actor)) throw new UnauthorizedAccessException();
    }

    private static void CheckRoute(string route)
    {
        WebsiteHost.ValidatePath(route);
        if (route.Length > 1024 || route.Contains(':') || !route.IsNormalized())
            throw new ArgumentException("Expected a canonical site path.", nameof(route));
    }

    private static bool Identifier(string name)
    {
        static bool Letter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '_';
        return !string.IsNullOrEmpty(name) && name.Length <= 64 && Letter(name[0]) &&
               name.All(c => Letter(c) || c is >= '0' and <= '9');
    }

    private enum Kind { Literal, Text, If, Else }
    private sealed class Instruction
    {
        internal readonly Kind Kind;
        internal readonly string Value;
        internal readonly Func<SjxRenderContext,CancellationToken,Task<string?>>? Handler;
        internal int Jump;
        internal Instruction(Kind kind, string value, Func<SjxRenderContext,CancellationToken,Task<string?>>? handler = null)
        {
            Kind = kind;
            Value = value;
            Handler = handler;
        }
    }

    private sealed class Page
    {
        internal readonly SjxSource Source;
        private readonly List<Instruction> code;
        internal Page(string source, List<Instruction> code)
        {
            Source = new SjxSource(source);
            this.code = code;
        }

        internal async Task<string> Execute(SjxRenderContext context, CancellationToken token)
        {
            var output = new StringBuilder();
            var values = new Dictionary<string,string>();
            int remaining = MaxOutput;
            for (int pc = 0; pc < code.Count;)
            {
                token.ThrowIfCancellationRequested();
                var instruction = code[pc++];
                if (instruction.Kind == Kind.Else) { pc = instruction.Jump; continue; }
                var text = instruction.Value;
                if (instruction.Kind != Kind.Literal)
                {
                    if (!values.TryGetValue(instruction.Value, out var value))
                    {
                        value = await instruction.Handler!(context, token).ConfigureAwait(false) ?? "";
                        if ((remaining -= value.Length) < 0) throw new InvalidOperationException("Handler result too large.");
                        values.Add(instruction.Value, value);
                    }
                    if (instruction.Kind == Kind.If)
                    {
                        if (string.IsNullOrWhiteSpace(value) || value == "0" || value.Equals("false",StringComparison.OrdinalIgnoreCase))
                            pc = instruction.Jump;
                        continue;
                    }
                    text = WebUtility.HtmlEncode(value);
                }
                if (text.Length > MaxOutput - output.Length) throw new InvalidOperationException("Rendered page too large.");
                output.Append(text);
            }
            return output.ToString();
        }
    }

    private Page Compile(string source)
    {
        if (source == null) throw new ArgumentNullException(nameof(source));
        if (source.Length > MaxSource) throw new FormatException("Template exceeds its source limit.");
        var code = new List<Instruction>();
        var open = new Stack<Instruction>();
        var literal = new StringBuilder();
        int count = 0;
        void Flush()
        {
            if (literal.Length == 0) return;
            code.Add(new Instruction(Kind.Literal,literal.ToString()));
            literal.Clear();
        }
        for (int pos = 0; pos < source.Length;)
        {
            int start = source.IndexOf("{{",pos,StringComparison.Ordinal);
            if (start < 0) { literal.Append(source,pos,source.Length-pos); break; }
            if (start > pos && source[start - 1] == '\\')
            {
                literal.Append(source, pos, start-pos-1).Append("{{");
                pos = start + 2;
                continue;
            }
            literal.Append(source,pos,start-pos);
            Flush();
            int end = source.IndexOf("}}", start+2, StringComparison.Ordinal);
            if (end < 0 || end - start > 96 || ++count > 4096) throw new FormatException("Invalid or excessive template expressions.");
            string tag = source.Substring(start+2,end-start-2).Trim();
            pos = end + 2;
            if (tag == "else" || tag == "/if")
            {
                if (open.Count == 0) throw new FormatException("Unmatched conditional block.");
                var block = open.Pop();
                if (tag == "else")
                {
                    if (block.Kind != Kind.If) throw new FormatException("Duplicate else block.");
                    var skip = new Instruction(Kind.Else,"");
                    code.Add(skip);
                    open.Push(skip);
                }
                block.Jump = code.Count;
                continue;
            }
            bool conditional = tag.StartsWith("#if ",StringComparison.Ordinal);
            string name = conditional ? tag.Substring(4).Trim() : tag;
            if (!Identifier(name)) throw new FormatException("Invalid handler expression.");
            Func<SjxRenderContext,CancellationToken,Task<string?>>? handler;
            lock (gate) handlers.TryGetValue(name,out handler);
            if (handler == null) throw new FormatException("Unknown template handler.");
            var operation = new Instruction(conditional ? Kind.If : Kind.Text, name, handler);
            code.Add(operation);
            if (!conditional) continue;
            if (open.Count >= 32) throw new FormatException("Conditional nesting limit exceeded.");
            open.Push(operation);
        }
        if (open.Count != 0) throw new FormatException("Missing /if.");
        Flush();
        return new Page(source,code);
    }
}
