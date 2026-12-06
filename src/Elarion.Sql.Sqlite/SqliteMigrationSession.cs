using System.Data.Common;
using Elarion.Migrations;
using Microsoft.Data.Sqlite;

namespace Elarion.Sql.Sqlite;

/// <summary>
/// A SQLite migration session over one dedicated connection (ADR-0060). An exclusive session holds the
/// per-file in-process gate (<paramref name="gate"/>) so concurrent runners serialize; disposal releases
/// the gate after closing the connection. Read-only sessions pass a null gate.
/// </summary>
internal sealed class SqliteMigrationSession(
    SqliteConnection connection,
    int commandTimeoutSeconds,
    SemaphoreSlim? gate) : IMigrationSession {
    public DbConnection Connection => connection;

    /// <summary>SQLite has no schemas: a stream's schema becomes the start of its history table's name (ADR-0143).</summary>
    public IMigrationHistory GetHistory(MigrationHistoryLocation location) {
        return new SqliteSchemaHistory(connection, SqliteSchemaHistory.TableNameOf(location), commandTimeoutSeconds);
    }

    public async Task ExecuteSqlAsync(string sql, DbTransaction? transaction, CancellationToken cancellationToken) {
        // Without a transaction (a no-transaction script): SQLite has full transactional DDL and no CREATE INDEX
        // CONCURRENTLY, so this is rarely needed; run it in autocommit mode (each statement commits on its
        // own), matching the "may be half-applied on failure" semantics the directive documents.
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = commandTimeoutSeconds;
        command.Transaction = (SqliteTransaction?)transaction;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync() {
        try {
            await connection.DisposeAsync();
        }
        finally {
            gate?.Release();
        }
    }
}
