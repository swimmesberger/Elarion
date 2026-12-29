using System.Data.Common;

namespace Elarion.Sql.Tenancy;

/// <summary>
/// The open data sources of a node's tenant stores (ADR-0160): one per store, made on first use, with the small pool the
/// provider gives it, and disposed once no scope has used it for <see cref="TenantStoreOptions.PoolIdleTimeout"/>, so
/// that a node holds connections only to the tenants it is serving. A scope leases the data source for its lifetime; a
/// data source is never disposed under a lease, an evicted one is disposed when its last lease ends.
/// </summary>
internal sealed class TenantDataSources(ITenantStoreProvider provider, TenantStoreOptions options, TimeProvider time)
    : IDisposable {
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Pool> _pools = new(StringComparer.Ordinal);
    private long _sweptAt = time.GetTimestamp();
    private bool _disposed;

    /// <summary>The number of data sources open; for tests.</summary>
    internal int Count {
        get {
            lock (_gate) {
                return _pools.Count;
            }
        }
    }

    /// <summary>Leases the data source of the store at <paramref name="location"/>, making it when there is none.</summary>
    public Lease Acquire(string location) {
        List<Pool>? idle;
        Pool pool;
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_pools.TryGetValue(location, out pool!)) {
                pool = new Pool(location, provider.CreateDataSource(location));
                _pools.Add(location, pool);
            }

            pool.Leases++;
            idle = SweepLocked();
        }

        DisposeAll(idle);
        return new Lease(this, pool);
    }

    /// <summary>
    /// Closes the data source of the store at <paramref name="location"/>: at once when no scope leases it, else when the
    /// last lease ends. The next lease makes a new one. A suspension and an erasure call it.
    /// </summary>
    public void Evict(string location) {
        Pool? closed = null;
        lock (_gate) {
            if (!_pools.Remove(location, out var pool)) return;

            pool.Evicted = true;
            if (pool.Leases == 0) closed = pool;
        }

        closed?.DataSource.Dispose();
    }

    /// <inheritdoc />
    public void Dispose() {
        List<Pool> pools;
        lock (_gate) {
            if (_disposed) return;

            _disposed = true;
            pools = [.. _pools.Values];
            _pools.Clear();
        }

        DisposeAll(pools);
    }

    private void Release(Pool pool) {
        var close = false;
        lock (_gate) {
            pool.Leases--;
            pool.LastUsed = time.GetTimestamp();
            if (pool.Leases == 0 && pool.Evicted) close = true;
        }

        if (close) pool.DataSource.Dispose();
    }

    // At most four sweeps per idle timeout, on a lease: no timer to own, and a node that serves nobody holds nothing it
    // has to sweep, because the provider's own pool closes idle connections.
    private List<Pool>? SweepLocked() {
        if (time.GetElapsedTime(_sweptAt) < options.PoolIdleTimeout / 4) return null;

        _sweptAt = time.GetTimestamp();
        List<Pool>? idle = null;
        foreach (var pool in _pools.Values)
            if (pool.Leases == 0 && time.GetElapsedTime(pool.LastUsed) >= options.PoolIdleTimeout)
                (idle ??= []).Add(pool);

        if (idle is null) return null;

        foreach (var pool in idle) _pools.Remove(pool.Location);
        return idle;
    }

    private static void DisposeAll(List<Pool>? pools) {
        if (pools is null) return;

        foreach (var pool in pools) pool.DataSource.Dispose();
    }

    internal sealed class Pool(string location, DbDataSource dataSource) {
        public string Location { get; } = location;
        public DbDataSource DataSource { get; } = dataSource;
        public int Leases { get; set; }
        public long LastUsed { get; set; }
        public bool Evicted { get; set; }
    }

    /// <summary>A scope's use of one data source; disposing it ends the use.</summary>
    internal sealed class Lease : IDisposable {
        private TenantDataSources? _owner;
        private readonly Pool _pool;

        internal Lease(TenantDataSources owner, Pool pool) {
            _owner = owner;
            _pool = pool;
        }

        public DbDataSource DataSource => _pool.DataSource;

        public void Dispose() {
            Interlocked.Exchange(ref _owner, null)?.Release(_pool);
        }
    }
}
