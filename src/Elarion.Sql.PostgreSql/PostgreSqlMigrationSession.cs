using System.Data.Common;
using System.Text.RegularExpressions;
using Elarion.Migrations;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Elarion.Sql.PostgreSql;

/// <summary>
/// A PostgreSQL migration session over one dedicated connection (ADR-0057). When it holds the
/// session-level <c>pg_advisory_lock</c>, disposal releases it before closing the connection — though a
/// broken connection releases it server-side anyway (session scope, no lock row to clean up). Closing goes
/// through the connection's lifetime owner: the pooled connection itself, or the
/// <see cref="UnpooledNpgsqlSession"/> a connection-string database opened it through.
/// </summary>
internal sealed partial class PostgreSqlMigrationSession : IMigrationSession {
    private readonly NpgsqlConnection _connection;
    private readonly IAsyncDisposable _lifetime;
    private readonly string? _schema;
    private readonly int _commandTimeoutSeconds;
    private readonly bool _holdsLock;
    private readonly long _advisoryLockKey;
    private readonly int _lockTimeoutSeconds;
    private readonly ILogger _logger;
    private readonly ModuleRoleProvisioner? _roles;
    private readonly PostgreSqlStepLocks _locks;

    internal PostgreSqlMigrationSession(
        NpgsqlConnection connection,
        IAsyncDisposable lifetime,
        string? schema,
        int commandTimeoutSeconds,
        bool holdsLock,
        long advisoryLockKey,
        int lockTimeoutSeconds,
        ILogger logger,
        PostgreSqlStepLocks locks,
        string? rolePrefix = null,
        string historyTableName = "elarion_schema_history",
        IReadOnlyList<string>? modulesWithoutSchema = null) {
        _connection = connection;
        _locks = locks;
        // A host with module roles (ADR-0172, ADR-0248): each stream runs under its module's database role.
        _roles = rolePrefix is null
            ? null
            : new ModuleRoleProvisioner(connection, locks, rolePrefix, schema, historyTableName, commandTimeoutSeconds, holdsLock,
                logger, modulesWithoutSchema);
        _lifetime = lifetime;
        _commandTimeoutSeconds = commandTimeoutSeconds;
        _holdsLock = holdsLock;
        _advisoryLockKey = advisoryLockKey;
        _lockTimeoutSeconds = lockTimeoutSeconds;
        _logger = logger;
        _schema = schema;
    }

    public DbConnection Connection => _connection;

    /// <summary>
    /// The application's stream keeps its history in the schema of the connection's search path; a module's stream
    /// in the schema it names, which the history creates when missing (ADR-0143).
    /// </summary>
    public IMigrationHistory GetHistory(MigrationHistoryLocation location) {
        return new SchemaHistory(_connection, location.Schema ?? _schema, location.Schema is not null,
            location.TableName, _commandTimeoutSeconds);
    }

    public async Task ExecuteSqlAsync(string sql, DbTransaction? transaction, CancellationToken cancellationToken) {
        if (transaction is not null) {
            await using var command = new NpgsqlCommand(sql, _connection, (NpgsqlTransaction)transaction)
                { CommandTimeout = _commandTimeoutSeconds };
            await command.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        // Statement by statement: a multi-statement command travels as one simple-query message, which
        // PostgreSQL wraps in a single implicit transaction and which therefore breaks
        // CREATE INDEX CONCURRENTLY, the very statement the no-transaction directive exists for.
        foreach (var statement in SqlStatementSplitter.Read(sql))
            await _locks.ExecuteStatementAsync(statement, cancellationToken);
    }

    public Task BeginStepAsync(MigrationSessionStep step, CancellationToken cancellationToken) {
        return _locks.BeginStepAsync(step, cancellationToken);
    }

    public Task EndStepAsync(MigrationSessionStep step) {
        return _locks.EndStepAsync();
    }

    public MigrationLockConflict? FindLockConflict(Exception exception) {
        return _locks.FindConflict(exception);
    }

    /// <summary>
    /// Runs the output of <c>pg_dump --schema-only</c> (spec 0012). Two things in it are written for a restore into an
    /// empty database: <c>CREATE SCHEMA &lt;name&gt;;</c>, for the schema this session already created, is sent as
    /// <c>CREATE SCHEMA IF NOT EXISTS</c>; and the <c>SET</c> statements and the empty search path the dump sets outlive
    /// the transaction, so <c>RESET ALL</c> returns every setting to the connection's own, including the schema of the
    /// <c>Search Path</c>, before the later steps run.
    /// </summary>
    public async Task ExecuteBaselineScriptAsync(string sql, DbTransaction transaction,
        CancellationToken cancellationToken) {
        await ExecuteSqlAsync(PgDumpCreateSchema().Replace(sql, "CREATE SCHEMA IF NOT EXISTS $1;"), transaction,
            cancellationToken);
        await ExecuteSqlAsync("RESET ALL", transaction, cancellationToken);
    }

    /// <summary>
    /// Every table named <paramref name="tableName"/> outside the system schemas. The one in the schema the
    /// application's stream keeps its history in (the connection's <c>Search Path</c> schema, or
    /// <c>current_schema()</c> without one) comes back without a schema, the way that stream names its location.
    /// </summary>
    public async Task<IReadOnlyList<MigrationHistoryLocation>> FindHistoriesAsync(string tableName,
        CancellationToken cancellationToken) {
        const string sql = """
                           SELECT n.nspname::text, n.nspname::text = coalesce($2::text, current_schema()::text)
                           FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                           WHERE c.relname = $1 AND c.relkind IN ('r', 'p')
                             AND n.nspname <> 'information_schema' AND n.nspname NOT LIKE 'pg\_%'
                           ORDER BY n.nspname
                           """;
        await using var command = new NpgsqlCommand(sql, _connection) {
            CommandTimeout = _commandTimeoutSeconds,
            Parameters = {
                new NpgsqlParameter<string> { TypedValue = tableName },
                new NpgsqlParameter<string?> { TypedValue = _schema }
            }
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<MigrationHistoryLocation>();
        while (await reader.ReadAsync(cancellationToken)) {
            var isApplications = !reader.IsDBNull(1) && reader.GetBoolean(1);
            found.Add(new MigrationHistoryLocation {
                Schema = isApplications ? null : reader.GetString(0), TableName = tableName
            });
        }

        return found;
    }

    /// <summary>
    /// The ids in <c>__EFMigrationsHistory</c> of the schema the application's stream is in. The column is
    /// <c>MigrationId</c>, or <c>migration_id</c> where the context used snake_case names.
    /// </summary>
    public async Task<IReadOnlyList<string>> FindEntityFrameworkMigrationsAsync(CancellationToken cancellationToken) {
        const string find = """
                            SELECT n.nspname::text, a.attname::text
                            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
                            WHERE c.relname = $1 AND c.relkind IN ('r', 'p')
                              AND n.nspname = coalesce($2::text, current_schema()::text)
                              AND a.attname IN ('MigrationId', 'migration_id')
                            """;
        string table, column;
        await using (var command = new NpgsqlCommand(find, _connection) {
                         CommandTimeout = _commandTimeoutSeconds,
                         Parameters = {
                             new NpgsqlParameter<string> { TypedValue = PostgreSqlMigrationDatabaseTools.EfHistoryTable },
                             new NpgsqlParameter<string?> { TypedValue = _schema }
                         }
                     })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken)) {
            if (!await reader.ReadAsync(cancellationToken)) return [];

            table = PostgreSqlMigrationDatabaseTools.Quote(reader.GetString(0)) + "."
                    + PostgreSqlMigrationDatabaseTools.Quote(PostgreSqlMigrationDatabaseTools.EfHistoryTable);
            column = PostgreSqlMigrationDatabaseTools.Quote(reader.GetString(1));
        }

        await using var query = new NpgsqlCommand($"SELECT {column} FROM {table}", _connection) {
            CommandTimeout = _commandTimeoutSeconds
        };
        await using var rows = await query.ExecuteReaderAsync(cancellationToken);
        var ids = new List<string>();
        while (await rows.ReadAsync(cancellationToken)) ids.Add(rows.GetString(0));
        return ids;
    }

    /// <summary>
    /// Drops the schema of an orphaned stream with everything in it (<c>DROP SCHEMA … CASCADE</c>): its tables, its data
    /// and its history. Refused for the schema the application's stream lives in and for <c>public</c>, whose objects
    /// belong to whatever else uses the database: there the orphaned stream's tables are dropped by hand.
    /// </summary>
    public async Task<bool> DropStreamAsync(MigrationHistoryLocation history, CancellationToken cancellationToken) {
        var schema = history.Schema
                     ?? throw new MigrationException(
                         $"The history {history} is the application's stream's; it is never dropped as a stream.");
        string? current;
        await using (var query = new NpgsqlCommand("SELECT coalesce($1::text, current_schema()::text)", _connection) {
                         CommandTimeout = _commandTimeoutSeconds,
                         Parameters = { new NpgsqlParameter<string?> { TypedValue = _schema } }
                     }) {
            current = await query.ExecuteScalarAsync(cancellationToken) as string;
        }

        if (schema == "public" || schema == current)
            throw new MigrationException(
                $"Schema '{schema}' is {(schema == current ? "where the application's stream lives" : "the database's default schema")}; "
                + "it is not dropped as a stream's schema. Drop the orphaned stream's tables and its history table "
                + $"{PostgreSqlMigrationDatabaseTools.Quote(schema)}.{PostgreSqlMigrationDatabaseTools.Quote(history.TableName)} by hand.");

        await _locks.ExecuteInTransactionAsync($"Dropping schema '{schema}'",
            [$"DROP SCHEMA IF EXISTS {PostgreSqlMigrationDatabaseTools.Quote(schema)} CASCADE"], cancellationToken);

        // The module's role goes with its schema (ADR-0172), once no other database of the cluster still holds its objects.
        if (_roles is not null && await _roles.DropRoleAsync(schema, cancellationToken))
            _logger.LogInformation("Dropped the database role of the stream in schema {Schema}.", schema);

        return true;
    }

    public async Task BeginPlanAsync(MigrationSessionPlan plan, CancellationToken cancellationToken) {
        if (_roles is not null) await _roles.BeginAsync(plan, cancellationToken);
    }

    public Task EnterStreamAsync(string? stream, CancellationToken cancellationToken) {
        return _roles?.EnterAsync(stream, cancellationToken) ?? Task.CompletedTask;
    }

    public Task CompleteStreamAsync(string? stream, CancellationToken cancellationToken) {
        return _roles?.CompleteAsync(stream, cancellationToken) ?? Task.CompletedTask;
    }

    public async Task EndPlanAsync(CancellationToken cancellationToken) {
        if (_roles is not null) await _roles.EndAsync(cancellationToken);
    }

    // Exactly pg_dump's line: CREATE SCHEMA, one (possibly quoted) name, a semicolon. Anything else is left alone.
    [GeneratedRegex("""^CREATE SCHEMA ("(?:[^"]|"")+"|[^\s;"]+);$""", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex PgDumpCreateSchema();

    public async ValueTask DisposeAsync() {
        // A run that failed midway left a stream's role set: the login takes its own back, so a pooled connection goes
        // back to the pool as the login and the advisory lock is released by the login that took it.
        if (_roles?.CurrentRole is not null)
            try {
                await _roles.ResetAsync(CancellationToken.None);
            }
            catch (Exception ex) {
                _logger.LogDebug(ex, "Resetting the migration session's role failed; the connection will be discarded.");
            }

        if (_holdsLock) await ReleaseLockAsync();

        await _lifetime.DisposeAsync();
    }

    private async Task ReleaseLockAsync() {
        // Deliberately not the caller's token: a cancelled startup must still unlock, because a pooled
        // connection (the data-source overload) returned with the session lock held would block every
        // later runner until the pool prunes it. The unlock itself is instantaneous.
        try {
            await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock($1)", _connection) {
                CommandTimeout = _lockTimeoutSeconds,
                Parameters = { new NpgsqlParameter<long> { TypedValue = _advisoryLockKey } }
            };
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (Exception ex) {
            // A broken connection releases the session lock by itself.
            _logger.LogDebug(ex, "Releasing the migration advisory lock failed; the connection will release it.");
        }
    }
}
