using System.Data;
using System.Data.Common;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Sql.Stores;

namespace Elarion.Queues;

/// <summary>Where the statements of the queue differ between PostgreSQL and SQLite, which has one writer and no arrays.</summary>
internal sealed class QueueDialect {
    public static readonly QueueDialect PostgreSql = new(true);
    public static readonly QueueDialect Sqlite = new(false);

    private QueueDialect(bool isPostgreSql) {
        IsPostgreSql = isPostgreSql;
        if (!isPostgreSql) return;

        KeyShare = SqlStatement.Verbatim(" FOR KEY SHARE");
        ForUpdate = SqlStatement.Verbatim(" FOR UPDATE");
        SkipLocked = SqlStatement.Verbatim(" FOR UPDATE SKIP LOCKED");
        SkipLockedOfM = SqlStatement.Verbatim(" FOR UPDATE OF m SKIP LOCKED");
        SkipLockedNoKey = SqlStatement.Verbatim(" FOR NO KEY UPDATE SKIP LOCKED");
    }

    public static QueueDialect Of(DbConnection connection) {
        return StoreDatabase.PostgreSqlOrSqlite(connection, "The Elarion queue") == StoreProvider.PostgreSql ? PostgreSql : Sqlite;
    }

    public bool IsPostgreSql { get; }
    public SqlStatement KeyShare { get; } = SqlStatement.Empty;
    public SqlStatement ForUpdate { get; } = SqlStatement.Empty;
    public SqlStatement SkipLocked { get; } = SqlStatement.Empty;
    public SqlStatement SkipLockedOfM { get; } = SqlStatement.Empty;
    public SqlStatement SkipLockedNoKey { get; } = SqlStatement.Empty;

    /// <summary>That what stands before it is one of <paramref name="values"/>.</summary>
    public SqlStatement In(IReadOnlyCollection<string> values) {
        return IsPostgreSql ? new SqlStatement($"= ANY({SqlArray.Of(values)})") : new SqlStatement($"IN {values}");
    }

    /// <summary>That what stands before it is one of <paramref name="ids"/>.</summary>
    public SqlStatement In(IReadOnlyCollection<Guid> ids) {
        return IsPostgreSql ? new SqlStatement($"= ANY({SqlArray.Of(ids)})") : new SqlStatement($"IN {ids}");
    }

    /// <summary><c>n(queue)</c>, a row for each of <paramref name="queues"/>.</summary>
    public SqlStatement Rows(IReadOnlyList<string> queues) {
        if (IsPostgreSql) return new SqlStatement($"unnest({SqlArray.Of(queues)}) AS n(queue)");

        var rows = new SqlStatement($"SELECT {queues[0]} AS queue");
        for (var index = 1; index < queues.Count; index++) rows += new SqlStatement($" UNION ALL SELECT {queues[index]}");
        return new SqlStatement($"({rows}) AS n");
    }

    /// <summary>
    /// The clock of the leases, <paramref name="offset"/> from now: the database's, so nodes whose clocks differ agree. The
    /// processes that share a SQLite file share a machine.
    /// </summary>
    public SqlStatement LeaseClock(TimeSpan offset) {
        return IsPostgreSql ? new SqlStatement($"clock_timestamp() + {offset}") : new SqlStatement($"{DateTimeOffset.UtcNow + offset}");
    }

    /// <summary>
    /// Whether the triggers of the order may not see in <paramref name="transaction"/> what committed while they waited for a
    /// key (<see cref="MessageOrder"/>).
    /// </summary>
    public bool MayMissOrder(DbTransaction? transaction) {
        return IsPostgreSql && transaction is not null && transaction.IsolationLevel is not (IsolationLevel.ReadCommitted
            or IsolationLevel.ReadUncommitted or IsolationLevel.Unspecified);
    }

    public static bool IsUniqueViolation(Exception exception) {
        // By SQLite's text: its driver keeps the code in a type of its own, which this package does not reference.
        return exception is DbException { SqlState: "23505" }
               || (IsSqlite(exception) && exception.Message.Contains("UNIQUE constraint failed", StringComparison.Ordinal));
    }

    /// <summary>Whether another writer of the SQLite file was in the way, which the next try gets past.</summary>
    public static bool IsBusy(Exception exception, IConcurrencyFailureClassifier[] classifiers) {
        return IsSqlite(exception)
               && classifiers.Any(classifier => classifier.Classify(exception) == ConcurrencyFailureKind.LockNotAvailable);
    }

    /// <summary>Whether a statement gave up waiting for a lock that another PostgreSQL transaction holds.</summary>
    public bool IsLockTimeout(Exception exception) {
        return IsPostgreSql && exception is DbException { SqlState: "55P03" };
    }

    private static bool IsSqlite(Exception exception) {
        return exception is DbException
               && exception.GetType().FullName?.StartsWith("Microsoft.Data.Sqlite.", StringComparison.Ordinal) == true;
    }
}

/// <summary>The dialect of the host's database, read from the first connection.</summary>
internal sealed class QueueDatabase {
    private volatile QueueDialect? _dialect;

    public async ValueTask<QueueDialect> DialectAsync(ISqlStatementSession session, CancellationToken ct) {
        return _dialect ??= QueueDialect.Of(await session.GetConnectionAsync(ct).ConfigureAwait(false));
    }
}
