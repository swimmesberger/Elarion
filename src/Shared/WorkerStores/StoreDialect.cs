using System.Data;
using System.Data.Common;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.WorkerStores;

/// <summary>
/// Where the statements of the queue and of the journal differ between PostgreSQL and SQLite, which has one writer and no
/// arrays; compiled into both packages.
/// </summary>
internal sealed class StoreDialect {
    public static readonly StoreDialect PostgreSql = new(true);
    public static readonly StoreDialect Sqlite = new(false);

    private StoreDialect(bool isPostgreSql) {
        IsPostgreSql = isPostgreSql;
        if (!isPostgreSql) return;

        KeyShare = SqlStatement.Verbatim(" FOR KEY SHARE");
        ForShare = SqlStatement.Verbatim(" FOR SHARE");
        ForNoKeyUpdate = SqlStatement.Verbatim(" FOR NO KEY UPDATE");
        ForUpdate = SqlStatement.Verbatim(" FOR UPDATE");
        SkipLocked = SqlStatement.Verbatim(" FOR UPDATE SKIP LOCKED");
        SkipLockedOfM = SqlStatement.Verbatim(" FOR UPDATE OF m SKIP LOCKED");
        SkipLockedNoKey = SqlStatement.Verbatim(" FOR NO KEY UPDATE SKIP LOCKED");
    }

    public static StoreDialect Of(DbConnection connection, string store) {
        return StoreDatabase.PostgreSqlOrSqlite(connection, store) == StoreProvider.PostgreSql ? PostgreSql : Sqlite;
    }

    public bool IsPostgreSql { get; }
    public SqlStatement KeyShare { get; } = SqlStatement.Empty;
    public SqlStatement ForShare { get; } = SqlStatement.Empty;
    public SqlStatement ForNoKeyUpdate { get; } = SqlStatement.Empty;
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

    /// <summary><c>n(name)</c>, a row for each of <paramref name="names"/>.</summary>
    public SqlStatement Rows(IReadOnlyList<string> names) {
        if (IsPostgreSql) return new SqlStatement($"unnest({SqlArray.Of(names)}) AS n(name)");

        var rows = new SqlStatement($"SELECT {names[0]} AS name");
        for (var index = 1; index < names.Count; index++) rows += new SqlStatement($" UNION ALL SELECT {names[index]}");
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
    /// Writes a lease whose end <see cref="LeaseClock"/> tells, and answers the number of rows. On SQLite the clock is read
    /// here, not by the database, so <paramref name="statement"/> is made once the file is this node's: after a wait for
    /// another writer that outlasts the lease, a time read before it would be over when it is written.
    /// </summary>
    public async Task<int> WriteLeaseAsync(IServiceProvider services, Func<SqlStatement> statement, CancellationToken ct) {
        if (IsPostgreSql) return await services.GetRequiredService<ISqlSession>().ExecuteAsync(statement(), ct).ConfigureAwait(false);

        // It takes the write lock at its begin.
        await using var tx = await services.GetRequiredService<ISqlDatabase>().BeginTransactionAsync(ct).ConfigureAwait(false);
        var rows = await tx.ExecuteAsync(statement(), ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return rows;
    }

    /// <summary>
    /// Whether the triggers of the order may not see in <paramref name="transaction"/> what committed while they waited for a
    /// key (<c>MessageOrder</c>).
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
