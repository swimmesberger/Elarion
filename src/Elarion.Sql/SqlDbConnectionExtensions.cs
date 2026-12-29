using System.Data;
using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// Internal read plumbing over a <see cref="DbConnection"/> — the command/reader ceremony behind the single
/// public convenience surface, <see cref="SqlSessionExtensions"/> on <see cref="ISqlSession"/>. Deliberately
/// thin: no ORM, no statement generation. A closed connection is opened for the call and closed afterwards
/// (Dapper semantics); an already-open connection is left open. Not public: a raw-connection twin of the
/// session surface would look identical at the call site but skip transaction enlistment — callers who own a
/// connection bridge through <see cref="SqlConnectionSessionExtensions.AsSqlSession"/> instead.
/// </summary>
/// <remarks>
/// A call for a session gives the session along: the first statement of its transaction then takes the lock timeout with it
/// (<see cref="SqlSessionExecution"/>).
/// </remarks>
internal static class SqlDbConnectionExtensions {
    // ---- Self-mapping happy path ------------------------------------------------------------------

    /// <summary>Runs the query and materializes every row through the row type's generated mapper.</summary>
    public static Task<List<T>> QueryAsync<T>(
        this DbConnection connection, SqlInterpolatedStringHandler sql, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return connection.QueryAsync(T.SqlMapper, new SqlStatement(sql), cancellationToken);
    }

    /// <inheritdoc cref="QueryAsync{T}(DbConnection, SqlInterpolatedStringHandler, CancellationToken)"/>
    public static Task<List<T>> QueryAsync<T>(
        this DbConnection connection, SqlStatement sql, CancellationToken cancellationToken = default,
        ISqlStatementSession? session = null)
        where T : ISqlRecord<T> {
        return connection.QueryAsync(T.SqlMapper, sql, cancellationToken, session);
    }

    /// <summary>Runs the query and maps the first row, or returns <see langword="default"/> when empty.</summary>
    public static Task<T?> QueryFirstOrDefaultAsync<T>(
        this DbConnection connection, SqlInterpolatedStringHandler sql, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return connection.QueryFirstOrDefaultAsync(T.SqlMapper, new SqlStatement(sql), cancellationToken);
    }

    /// <inheritdoc cref="QueryFirstOrDefaultAsync{T}(DbConnection, SqlInterpolatedStringHandler, CancellationToken)"/>
    public static Task<T?> QueryFirstOrDefaultAsync<T>(
        this DbConnection connection, SqlStatement sql, CancellationToken cancellationToken = default,
        ISqlStatementSession? session = null)
        where T : ISqlRecord<T> {
        return connection.QueryFirstOrDefaultAsync(T.SqlMapper, sql, cancellationToken, session);
    }

    // ---- Explicit-mapper escape hatch (hand-written mappers, non-[SqlRecord] shapes) --------------

    /// <summary>Runs the query and materializes every row through <paramref name="mapper"/>.</summary>
    public static Task<List<T>> QueryAsync<T>(
        this DbConnection connection, ISqlRowMapper<T> mapper, SqlInterpolatedStringHandler sql,
        CancellationToken cancellationToken = default) {
        return connection.QueryAsync(mapper, new SqlStatement(sql), cancellationToken);
    }

    /// <inheritdoc cref="QueryAsync{T}(DbConnection, ISqlRowMapper{T}, SqlInterpolatedStringHandler, CancellationToken)"/>
    public static async Task<List<T>> QueryAsync<T>(
        this DbConnection connection, ISqlRowMapper<T> mapper, SqlStatement sql,
        CancellationToken cancellationToken = default, ISqlStatementSession? session = null) {
        var wasClosed = connection.State == ConnectionState.Closed;
        if (wasClosed) await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        try {
            var command = sql.CreateCommandToRun(connection);
            await using (command.ConfigureAwait(false)) {
                var reader = await command.RunReaderAsync(session, CommandBehavior.SingleResult, cancellationToken)
                    .ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    return await mapper.ReadAllAsync(reader, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Runs the query and maps the first row, or returns <see langword="default"/> when empty.</summary>
    public static Task<T?> QueryFirstOrDefaultAsync<T>(
        this DbConnection connection, ISqlRowMapper<T> mapper, SqlInterpolatedStringHandler sql,
        CancellationToken cancellationToken = default) {
        return connection.QueryFirstOrDefaultAsync(mapper, new SqlStatement(sql), cancellationToken);
    }

    /// <inheritdoc cref="QueryFirstOrDefaultAsync{T}(DbConnection, ISqlRowMapper{T}, SqlInterpolatedStringHandler, CancellationToken)"/>
    public static async Task<T?> QueryFirstOrDefaultAsync<T>(
        this DbConnection connection, ISqlRowMapper<T> mapper, SqlStatement sql,
        CancellationToken cancellationToken = default, ISqlStatementSession? session = null) {
        var wasClosed = connection.State == ConnectionState.Closed;
        if (wasClosed) await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        try {
            var command = sql.CreateCommandToRun(connection);
            await using (command.ConfigureAwait(false)) {
                var reader = await command
                    .RunReaderAsync(session, CommandBehavior.SingleResult | CommandBehavior.SingleRow, cancellationToken)
                    .ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    return await SqlRowReader.ReadFirstOrDefaultAsync(reader, mapper, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    // ---- Non-query / scalar (no mapper) -----------------------------------------------------------

    /// <summary>Executes a non-query statement and returns the affected row count.</summary>
    public static Task<int> ExecuteAsync(
        this DbConnection connection, SqlInterpolatedStringHandler sql, CancellationToken cancellationToken = default) {
        return connection.ExecuteAsync(new SqlStatement(sql), cancellationToken);
    }

    /// <inheritdoc cref="ExecuteAsync(DbConnection, SqlInterpolatedStringHandler, CancellationToken)"/>
    public static async Task<int> ExecuteAsync(
        this DbConnection connection, SqlStatement sql, CancellationToken cancellationToken = default,
        ISqlStatementSession? session = null) {
        var wasClosed = connection.State == ConnectionState.Closed;
        if (wasClosed) await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        try {
            var command = sql.CreateCommandToRun(connection);
            await using (command.ConfigureAwait(false)) {
                return await command.RunNonQueryAsync(session, cancellationToken).ConfigureAwait(false);
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    // ---- One value (spec 0048) ---------------------------------------------------------------------

    /// <summary>
    /// Runs the query and reads the one column of its one row as <typeparamref name="T"/> (spec 0048). With
    /// <paramref name="required"/>, no row throws and NULL throws unless <typeparamref name="T"/> is a nullable value
    /// type; without it, both answer <see langword="default"/>. More than one row or column throws.
    /// </summary>
    public static async Task<T?> QueryValueAsync<T>(
        this DbConnection connection, SqlStatement sql, bool required, CancellationToken cancellationToken,
        ISqlStatementSession? session = null) {
        SqlValueReader.EnsureReadable<T>();
        var wasClosed = connection.State == ConnectionState.Closed;
        if (wasClosed) await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        try {
            var command = sql.CreateCommandToRun(connection);
            await using (command.ConfigureAwait(false)) {
                var reader = await command.RunReaderAsync(session, CommandBehavior.SingleResult, cancellationToken)
                    .ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    return await SqlValueReader.ReadOneAsync<T>(reader, !required, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Runs the query and reads the one column of every row as <typeparamref name="T"/> (spec 0048).</summary>
    public static async Task<List<T>> QueryValuesAsync<T>(
        this DbConnection connection, SqlStatement sql, CancellationToken cancellationToken,
        ISqlStatementSession? session = null) {
        SqlValueReader.EnsureReadable<T>();
        var wasClosed = connection.State == ConnectionState.Closed;
        if (wasClosed) await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        try {
            var command = sql.CreateCommandToRun(connection);
            await using (command.ConfigureAwait(false)) {
                var reader = await command.RunReaderAsync(session, CommandBehavior.SingleResult, cancellationToken)
                    .ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    return await SqlValueReader.ReadAllAsync<T>(reader, false, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    // ---- Single-row (throws on more than one) -----------------------------------------------------

    /// <summary>
    /// Runs the query and maps the single row, or returns <see langword="default"/> when empty; throws
    /// <see cref="InvalidOperationException"/> if the query returns more than one row (a stricter
    /// get-by-key than <c>QueryFirstOrDefaultAsync</c>, which silently takes the first of many).
    /// </summary>
    public static Task<T?> QuerySingleOrDefaultAsync<T>(
        this DbConnection connection, SqlInterpolatedStringHandler sql, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return connection.QuerySingleOrDefaultAsync<T>(new SqlStatement(sql), cancellationToken);
    }

    /// <inheritdoc cref="QuerySingleOrDefaultAsync{T}(DbConnection, SqlInterpolatedStringHandler, CancellationToken)"/>
    public static async Task<T?> QuerySingleOrDefaultAsync<T>(
        this DbConnection connection, SqlStatement sql, CancellationToken cancellationToken = default,
        ISqlStatementSession? session = null)
        where T : ISqlRecord<T> {
        var mapper = T.SqlMapper;
        var wasClosed = connection.State == ConnectionState.Closed;
        if (wasClosed) await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        try {
            var command = sql.CreateCommandToRun(connection);
            await using (command.ConfigureAwait(false)) {
                var reader = await command.RunReaderAsync(session, CommandBehavior.SingleResult, cancellationToken)
                    .ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    return await SqlRowReader.ReadSingleOrDefaultAsync(reader, mapper, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    // ---- Streaming (unbuffered) — O(1) per query, O(0) per row ------------------------------------

    /// <summary>
    /// Streams the query's rows without buffering them into a list — for large exports. The connection
    /// is held open for the whole enumeration; enumerate fully (or break) promptly. Outside a transaction
    /// (<paramref name="inTransaction"/> is <see langword="false"/> and no ambient
    /// <see cref="System.Transactions.Transaction"/> is set), an enumeration left before the end of the result
    /// cancels the command; inside one it reads the rest of the result.
    /// </summary>
    public static IAsyncEnumerable<T> QueryUnbufferedAsync<T>(
        this DbConnection connection, SqlInterpolatedStringHandler sql, bool inTransaction,
        CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return connection.QueryUnbufferedAsync<T>(new SqlStatement(sql), inTransaction, cancellationToken);
    }

    /// <inheritdoc cref="QueryUnbufferedAsync{T}(DbConnection, SqlInterpolatedStringHandler, bool, CancellationToken)"/>
    public static async IAsyncEnumerable<T> QueryUnbufferedAsync<T>(
        this DbConnection connection, SqlStatement sql, bool inTransaction,
        [System.Runtime.CompilerServices.EnumeratorCancellation]
        CancellationToken cancellationToken = default, ISqlStatementSession? session = null)
        where T : ISqlRecord<T> {
        var mapper = T.SqlMapper;
        var wasClosed = connection.State == ConnectionState.Closed;
        if (wasClosed) await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        try {
            var command = sql.CreateCommandToRun(connection);
            await using (command.ConfigureAwait(false)) {
                var reader = await command.RunReaderAsync(session, CommandBehavior.SingleResult, cancellationToken)
                    .ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    var finished = false;
                    try {
                        await foreach
                            (var row in mapper.ReadAllStreamAsync(reader, cancellationToken).ConfigureAwait(false))
                            yield return row;

                        finished = true;
                    }
                    finally {
                        if (!finished && !inTransaction && System.Transactions.Transaction.Current is null)
                            CancelBeforeDispose(command);
                    }
                }
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    // Disposing a reader before its end reads every row that is left: Npgsql's Close consumes the result, so a `break`
    // after 10 of 1,000,000 rows waited 1.5 s; cancelling first, a few milliseconds. Cancel asks the server to stop the
    // statement (Npgsql sends a cancel request on a connection of its own), and the dispose then reads only what is
    // already on the way. Inside a transaction the cancelled statement would abort the caller's transaction (25P02 on
    // the next statement), so the caller passes whether one is open and the rest is read there. SQLite's Cancel does
    // nothing, and its reader stops without reading on. A failing cancel only costs the drain it would have saved, so
    // it never replaces the exception that ended the enumeration, nor turns a `break` into one.
    private static void CancelBeforeDispose(DbCommand command) {
        try {
            command.Cancel();
        }
        catch {
            // The dispose reads the rest of the result instead.
        }
    }
}
