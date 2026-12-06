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

    internal PostgreSqlMigrationSession(
        NpgsqlConnection connection,
        IAsyncDisposable lifetime,
        string? schema,
        int commandTimeoutSeconds,
        bool holdsLock,
        long advisoryLockKey,
        int lockTimeoutSeconds,
        ILogger logger) {
        _connection = connection;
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
        foreach (var statement in SqlStatementSplitter.Split(sql)) {
            await using var command = new NpgsqlCommand(statement, _connection)
                { CommandTimeout = _commandTimeoutSeconds };
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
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

    // Exactly pg_dump's line: CREATE SCHEMA, one (possibly quoted) name, a semicolon. Anything else is left alone.
    [GeneratedRegex("""^CREATE SCHEMA ("(?:[^"]|"")+"|[^\s;"]+);$""", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex PgDumpCreateSchema();

    public async ValueTask DisposeAsync() {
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
