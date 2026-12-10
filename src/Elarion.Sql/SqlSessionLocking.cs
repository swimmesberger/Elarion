using System.Data;
using System.Data.Common;
using Elarion.Abstractions.Coordination;

namespace Elarion.Sql;

/// <summary>What a lock on the session runs on the database the session's transaction belongs to (ADR-0151).</summary>
internal enum SqlLockDialect {
    /// <summary>A row lock clause on the find, and <c>pg_advisory_xact_lock</c>.</summary>
    PostgreSql,

    /// <summary>Nothing: the transaction's write lock already excludes every other writer.</summary>
    Sqlite
}

/// <summary>The checks every lock on the session makes before it runs, and the statement texts it runs.</summary>
internal static class SqlSessionLocking {
    internal const string AdvisoryLock = "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))";

    internal const string TryAdvisoryLock = "SELECT pg_try_advisory_xact_lock(hashtextextended(@key, 0))";

    /// <summary>
    /// The dialect of the session's transaction; throws for the ways a lock would silently protect nothing: no
    /// transaction, a SQLite transaction that is not a write transaction, and a provider without locks.
    /// </summary>
    /// <remarks>
    /// The provider is recognised by the transaction's connection type, as the rest of the tier does (it takes no driver
    /// dependency), and the check is an allow-list, so an unknown provider fails closed.
    /// </remarks>
    internal static SqlLockDialect EnsureLockable(ISqlStatementSession session) {
        ArgumentNullException.ThrowIfNull(session);
        if (session.CurrentTransaction is not { } transaction)
            throw new InvalidOperationException(
                "A lock on the SQL session needs a transaction: outside one it would end with its own statement. Lock " +
                "inside a command (the pipeline's unit of work) or a transaction you opened on the session.");

        var connection = transaction.Connection
                         ?? throw new InvalidOperationException("The session's transaction has already ended.");
        if (SqlProviderDetection.IsNpgsql(connection)) return SqlLockDialect.PostgreSql;

        if (SqlProviderDetection.IsSqlite(connection)) {
            // Microsoft.Data.Sqlite begins a transaction with BEGIN IMMEDIATE, which takes the write lock, at every level
            // but ReadUncommitted, where it begins deferred and holds nothing until its first write. The session knows
            // when it began one; a transaction a caller began deferred and bridged with AsSqlSession is documented.
            if (transaction.IsolationLevel == IsolationLevel.ReadUncommitted
                || (session is SqlSession owned && ReferenceEquals(owned.DeferredSqliteTransaction, transaction)))
                throw new InvalidOperationException(
                    "A lock on SQLite needs a write transaction, and one at ReadUncommitted begins deferred, without the " +
                    "write lock. Lock in a transaction at another level.");
            return SqlLockDialect.Sqlite;
        }

        throw new NotSupportedException(
            $"Row and advisory locks need PostgreSQL or SQLite; the session's connection is '{connection.GetType().FullName}'.");
    }

    /// <summary>The row lock clause PostgreSQL appends to a find for <paramref name="mode"/>.</summary>
    internal static string Clause(RowLockMode mode) {
        return mode switch {
            RowLockMode.Update => " FOR UPDATE",
            RowLockMode.NoKeyUpdate => " FOR NO KEY UPDATE",
            RowLockMode.Share => " FOR SHARE",
            RowLockMode.KeyShare => " FOR KEY SHARE",
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not a row lock mode.")
        };
    }

    internal static DbCommand AdvisoryCommand(DbConnection connection, DbTransaction transaction, string text, string key) {
        var command = connection.CreateCommand();
        command.CommandText = text;
        command.Transaction = transaction;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "key";
        parameter.Value = key;
        command.Parameters.Add(parameter);
        return command;
    }
}
