using System.Data.Common;
using Elarion.Migrations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Sql.Tenancy;

/// <summary>What a node needs to know about one tenant to open its store: its state, location and position.</summary>
internal sealed record TenantEntry(string TenantId, TenantState State, string? Location, MigrationPosition Position) {
    public static TenantEntry Of(TenantRow row) {
        return new TenantEntry(row.TenantId, row.State, row.Location, MigrationPosition.Parse(row.PlanPosition));
    }
}

/// <summary>
/// Each node's copy of the tenant catalog (ADR-0160), so that opening a tenant's store costs no catalog read. Read in
/// full on first use; read again in the background once it is older than
/// <see cref="TenantStoreOptions.CatalogRefreshInterval"/>, while the scopes that asked keep the copy they have; read
/// again at once when a scope asks for a tenant the copy does not know (at most once a second), so that a tenant
/// provisioned on another node is served here without waiting. A lifecycle operation on this node updates the copy
/// itself.
/// </summary>
internal sealed class TenantDirectory {
    private static readonly TimeSpan MissRefreshInterval = TimeSpan.FromSeconds(1);

    private readonly DbDataSource _catalog;
    private readonly TenantStoreOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private Dictionary<string, TenantEntry>? _entries;
    private long _loadedAt;
    private int _refreshing;

    public TenantDirectory(DbDataSource catalog, TenantStoreOptions options, TimeProvider time,
        ILogger<TenantDirectory>? logger = null) {
        _catalog = catalog;
        _options = options;
        _time = time;
        _logger = logger ?? (ILogger)NullLogger.Instance;
    }

    /// <summary>The tenant as this node knows it, or <see langword="null"/> when the catalog knows none of that id.</summary>
    public TenantEntry? Find(string tenantId) {
        var entries = Volatile.Read(ref _entries);
        if (entries is null) {
            entries = Load();
        }
        else if (_time.GetElapsedTime(Volatile.Read(ref _loadedAt)) >= _options.CatalogRefreshInterval) {
            RefreshInBackground();
        }

        if (entries.TryGetValue(tenantId, out var entry)) return entry;
        if (_time.GetElapsedTime(Volatile.Read(ref _loadedAt)) < MissRefreshInterval) return null;

        return Load().GetValueOrDefault(tenantId);
    }

    /// <summary>
    /// Every tenant as this node knows it: the copy, read on first use and refreshed in the background once it is older
    /// than the interval, as for <see cref="Find"/>. What the loop across stores visits (ADR-0164).
    /// </summary>
    public IReadOnlyCollection<TenantEntry> List() {
        var entries = Volatile.Read(ref _entries);
        if (entries is null)
            entries = Load();
        else if (_time.GetElapsedTime(Volatile.Read(ref _loadedAt)) >= _options.CatalogRefreshInterval)
            RefreshInBackground();

        return entries.Values;
    }

    /// <summary>Records what this node just changed in the catalog, so that it holds here at once.</summary>
    public void Put(TenantEntry entry) {
        lock (_gate) {
            if (_entries is null) return;

            _entries = new Dictionary<string, TenantEntry>(_entries, StringComparer.Ordinal) {
                [entry.TenantId] = entry
            };
        }
    }

    /// <summary>Forgets the copy, so that the next scope reads the catalog again.</summary>
    public void Invalidate() {
        lock (_gate) {
            _entries = null;
        }
    }

    private Dictionary<string, TenantEntry> Load() {
        lock (_gate) {
            // Another thread may have loaded it while this one waited.
            if (_entries is not null && _time.GetElapsedTime(_loadedAt) < MissRefreshInterval) return _entries;

            var entries = Read();
            _entries = entries;
            Volatile.Write(ref _loadedAt, _time.GetTimestamp());
            return entries;
        }
    }

    private void RefreshInBackground() {
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return;

        _ = Task.Run(() => {
            try {
                Load();
            }
            catch (Exception ex) {
                // The copy it has stays in use; the next scope after the interval tries again.
                _logger.LogWarning(ex, "Reading the tenant catalog failed; the node keeps the copy it has.");
            }
            finally {
                Volatile.Write(ref _refreshing, 0);
            }
        });
    }

    // Synchronous on purpose: the SQL session asks for its data source synchronously, on its first statement.
    private Dictionary<string, TenantEntry> Read() {
        var entries = new Dictionary<string, TenantEntry>(StringComparer.Ordinal);
        using var connection = _catalog.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT tenant_id, state, location, plan_position FROM elarion_tenants";
        using var reader = command.ExecuteReader();
        while (reader.Read()) {
            var id = reader.GetString(0);
            entries[id] = new TenantEntry(
                id,
                Enum.Parse<TenantState>(reader.GetString(1)),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                MigrationPosition.Parse(reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return entries;
    }
}
