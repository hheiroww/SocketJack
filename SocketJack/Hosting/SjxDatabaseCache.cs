#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SocketJack.Net.Database;

namespace SocketJack.Hosting
{
    /// <summary>
    /// Encrypted, single-writer DataServer storage for a site's bounded SJX page cache.
    /// The whole table is loaded at startup. Serving a page never requires a disk lookup.
    /// Use a dedicated service-private path and stable DataServer key. Dispose on shutdown.
    /// </summary>
    public sealed class SjxDatabaseCache : IDisposable
    {
        private readonly object gate = new object();
        private readonly DataServer server;
        private readonly Table table;
        private SjxCacheRow[] current;
        private SjxCacheRow[]? pending;
        private Task? writer;
        private Exception? failure;
        private bool closed;

        /// <summary>Open a private database file without creating a network listener.</summary>
        public SjxDatabaseCache(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !Path.HasExtension(path))
                throw new ArgumentException("Use a dedicated absolute database file path.", nameof(path));
            path = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            server = new DataServer("SJX pages", hosted: true, loadFromDisk: false) {
                DataPath = path, AutoSave = false, EnablePayloadEncryption = true, RequireEncryptedPayload = true
            };
            try {
                bool existing = File.Exists(path);
                if (existing) {
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("A page cache cannot be a link.");
                    server.Load();
                }
                var database = server.Databases.GetOrAdd("Sjx", _ => {
                    if (existing) throw new InvalidDataException("Expected the page cache database.");
                    return new Database("Sjx");
                });
                table = database.Tables.GetOrAdd("RenderedPages", _ => {
                    if (existing) throw new InvalidDataException("Expected the page cache table.");
                    return new Table("RenderedPages") { Columns = new System.Collections.Generic.List<Column> { new Column("Page", typeof(string)) } };
                });
                current = table.Rows.Select(row => JsonSerializer.Deserialize<SjxCacheRow>((string)row[0]) ??
                    throw new InvalidDataException("Invalid page cache row.")).ToArray();
            }
            catch { server.Dispose(); throw; }
        }

        internal SjxCacheRow[] Load()
        {
            lock (gate) {
                if (closed) throw new ObjectDisposedException(nameof(SjxDatabaseCache));
                return current.ToArray();
            }
        }

        // The renderer supplies a complete immutable snapshot under its own revision lock.
        // At most one disk write and one newer snapshot may be outstanding.
        internal void Save(SjxCacheRow[] rows)
        {
            lock (gate) {
                if (closed) throw new ObjectDisposedException(nameof(SjxDatabaseCache));
                pending = current = rows;
                if (writer != null) return;
                if (ExecutionContext.IsFlowSuppressed()) writer = Task.Run(WriteAsync);
                else using (ExecutionContext.SuppressFlow()) writer = Task.Run(WriteAsync);
            }
        }

        private async Task WriteAsync()
        {
            while (true) {
                await Task.Delay(60).ConfigureAwait(false);
                SjxCacheRow[] snapshot;
                lock (gate) {
                    snapshot = pending!;
                    pending = null;
                }
                Exception? error = null;
                try {
                    table.Rows.Clear();
                    foreach (var row in snapshot)
                        table.Rows.Add(new object[] { JsonSerializer.Serialize(row) });
                    await server.SaveAsync().ConfigureAwait(false);
                }
                catch (Exception ex) { error = ex; }
                lock (gate) {
                    failure = error;
                    if (pending == null) { writer = null; return; }
                }
            }
        }

        /// <summary>Wait for pending encrypted writes. Propagates a persistence failure.</summary>
        public async Task FlushAsync()
        {
            Task? running;
            lock (gate) running = writer;
            if (running != null) await running.ConfigureAwait(false);
            lock (gate) if (failure != null) throw new IOException("Unable to persist the page cache.", failure);
        }

        /// <summary>Finish outstanding writes and release the database.</summary>
        public void Dispose()
        {
            lock (gate) {
                if (closed) return;
                closed = true;
            }
            try { FlushAsync().GetAwaiter().GetResult(); }
            finally { server.Dispose(); }
        }
    }
}
