using Elarion.Sql;
using Elarion.WorkerStores;

namespace Elarion.Queues;

/// <summary>The dialect of the host's database, read from the first connection.</summary>
internal sealed class QueueDatabase {
    private volatile StoreDialect? _dialect;

    public async ValueTask<StoreDialect> DialectAsync(ISqlStatementSession session, CancellationToken ct) {
        return _dialect ??= StoreDialect.Of(await session.GetConnectionAsync(ct).ConfigureAwait(false), "The Elarion queue");
    }
}
