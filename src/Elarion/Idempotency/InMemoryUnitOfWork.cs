using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.Logging;

namespace Elarion.Idempotency;

/// <summary>
/// A no-op <see cref="IUnitOfWork"/> for single-instance dev/test hosts with no database transaction. Commit
/// and rollback do nothing; the in-memory store manages its own dedup state and honors abandon/complete
/// explicitly. Registering a database for the SQL session (<c>AddElarionPostgreSql</c>, <c>AddElarionSqlite</c>)
/// replaces it with the session, whose transaction is the unit of work on both host tiers (ADR-0142).
/// </summary>
internal sealed class InMemoryUnitOfWork(ILogger<InMemoryUnitOfWork>? logger = null) : IUnitOfWork {
    private int _warned;

    /// <inheritdoc />
    public ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) {
        WarnOnce();
        return new ValueTask<IUnitOfWorkScope>(NoopScope.Instance);
    }

    private void WarnOnce() {
        if (logger is null || Interlocked.Exchange(ref _warned, 1) != 0) return;

        logger.LogWarning(
            "The in-memory (no-op) IUnitOfWork is in use: commit and rollback do nothing, so a failed command's " +
            "writes are NOT rolled back. It is for single-process dev/test only. Register the database " +
            "(AddElarionPostgreSql from Elarion.Sql.PostgreSql, AddElarionSqlite from Elarion.Sql.Sqlite): its " +
            "SQL session is the unit of work, with a real database transaction.");
    }

    private sealed class NoopScope : IUnitOfWorkScope {
        public static readonly NoopScope Instance = new();

        // There is no transaction to join, so every scope stands alone.
        public bool OwnsTransaction => true;

        public ValueTask CommitAsync(CancellationToken ct) {
            return default;
        }

        public ValueTask RollbackAsync(CancellationToken ct) {
            return default;
        }

        public ValueTask CreateSavepointAsync(string name, CancellationToken ct) {
            return default;
        }

        public ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) {
            return default;
        }

        public ValueTask DisposeAsync() {
            return default;
        }
    }
}
