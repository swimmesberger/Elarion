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

    /// <summary>
    /// The table <paramref name="tableName"/> itself, without a schema, and every table <c>{schema}_{tableName}</c>,
    /// with that schema: SQLite keeps a stream's history in a table whose name starts with the stream's schema.
    /// </summary>
    public async Task<IReadOnlyList<MigrationHistoryLocation>> FindHistoriesAsync(string tableName,
        CancellationToken cancellationToken) {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_schema WHERE type = 'table' ORDER BY name";
        command.CommandTimeout = commandTimeoutSeconds;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<MigrationHistoryLocation>();
        var suffix = "_" + tableName;
        while (await reader.ReadAsync(cancellationToken)) {
            var name = reader.GetString(0);
            if (string.Equals(name, tableName, StringComparison.OrdinalIgnoreCase))
                found.Add(new MigrationHistoryLocation { TableName = tableName });
            else if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                found.Add(new MigrationHistoryLocation { Schema = name[..^suffix.Length], TableName = tableName });
        }

        return found;
    }

    /// <summary>
    /// The ids in <c>__EFMigrationsHistory</c>. The column is <c>MigrationId</c>, or <c>migration_id</c> where the context
    /// used snake_case names.
    /// </summary>
    public async Task<IReadOnlyList<string>> FindEntityFrameworkMigrationsAsync(CancellationToken cancellationToken) {
        string? column;
        await using (var find = connection.CreateCommand()) {
            find.CommandText = "SELECT name FROM pragma_table_info('__EFMigrationsHistory') WHERE name IN ('MigrationId', 'migration_id')";
            find.CommandTimeout = commandTimeoutSeconds;
            column = await find.ExecuteScalarAsync(cancellationToken) as string;
        }

        if (column is null) return [];

        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT \"{column}\" FROM \"__EFMigrationsHistory\"";
        command.CommandTimeout = commandTimeoutSeconds;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<string>();
        while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>
    /// Drops the history table of an orphaned stream, and nothing else: SQLite has no schema that holds the stream's
    /// tables, and a table's name does not say for certain which stream created it, so those tables stay.
    /// </summary>
    public async Task<bool> DropStreamAsync(MigrationHistoryLocation history, CancellationToken cancellationToken) {
        if (history.Schema is null)
            throw new MigrationException(
                $"The history {history} is the application's stream's; it is never dropped as a stream.");

        var table = SqliteSchemaHistory.TableNameOf(history).Replace("\"", "\"\"", StringComparison.Ordinal);
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP TABLE IF EXISTS \"{table}\"";
        command.CommandTimeout = commandTimeoutSeconds;
        await command.ExecuteNonQueryAsync(cancellationToken);
        return false;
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
