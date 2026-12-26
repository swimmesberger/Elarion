using Elarion.Sql;
using Elarion.WorkerStores;

namespace Elarion.Journals;

/// <summary>The dialect of the host's database, read from the first connection, and the stores whose consumers are known there.</summary>
internal sealed class JournalDatabase {
    private readonly HashSet<string> _prepared = new(StringComparer.Ordinal);
    private volatile StoreDialect? _dialect;
    private int _resets;

    /// <summary>Goes up when a test emptied the tables, so the worker begins anew.</summary>
    public int Resets => Volatile.Read(ref _resets);

    public async ValueTask<StoreDialect> DialectAsync(ISqlStatementSession session, CancellationToken ct) {
        return _dialect ??= StoreDialect.Of(await session.GetConnectionAsync(ct).ConfigureAwait(false), "The Elarion journal");
    }

    /// <summary>Whether every journal and consumer of this build has its committed rows in the store.</summary>
    public bool IsPrepared(string store) {
        lock (_prepared) return _prepared.Contains(store);
    }

    public void Prepared(string store) {
        lock (_prepared) _prepared.Add(store);
    }

    /// <summary>Looks again in every store, for a test that emptied the tables.</summary>
    public void Forget() {
        lock (_prepared) _prepared.Clear();
        Interlocked.Increment(ref _resets);
    }
}
