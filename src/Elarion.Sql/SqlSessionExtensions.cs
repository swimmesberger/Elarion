using System.Data.Common;
using System.Runtime.CompilerServices;

namespace Elarion.Sql;

/// <summary>
/// The SQL tier's <b>single</b> query/execute convenience surface, on <see cref="ISqlStatementSession"/> — the
/// <see cref="ISqlSession"/>, the <see cref="ISqlOwnStoreSession"/> and every one-shot session: a connection paired with
/// its transaction intent. Every call runs on the session's connection and every write enlists
/// <see cref="ISqlStatementSession.CurrentTransaction"/> automatically, so nothing on this surface can accidentally run
/// outside the transaction its scope declared; there is deliberately no per-call transaction parameter and no
/// raw-connection twin of these methods.
/// </summary>
/// <remarks>
/// <para>
/// How you obtain the session states the transaction semantics: a handler injects the <b>scoped</b>
/// <see cref="ISqlSession"/> (writes join the framework unit of work); code that owns its connection — DI-free
/// hosts, tooling, tests, singleton-eligible handlers holding a <see cref="System.Data.Common.DbDataSource"/> —
/// bridges with <see cref="SqlConnectionSessionExtensions.AsSqlSession"/>, choosing its transaction (or per-call
/// auto-commit) once at wrap time.
/// </para>
/// <para>
/// Reads run on the session's connection, which — when a transaction is active — is mid-transaction; on the
/// supported providers (Npgsql, Microsoft.Data.Sqlite) every statement on that connection participates in the
/// open transaction, so reads observe the scope's own uncommitted writes.
/// </para>
/// </remarks>
public static class SqlSessionExtensions {
    // ---- Reads (self-mapping happy path) ----------------------------------------------------------

    /// <summary>Runs the query and materializes every row through the row type's generated mapper.</summary>
    public static async Task<List<T>> QueryAsync<T>(
        this ISqlStatementSession session, SqlStatement sql, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        // Built before the connection is obtained: a statement that cannot build (e.g. an empty IN list)
        // must fail without touching the database. The same ordering applies to every method below.
        sql.EnsureBuilt();
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QueryAsync<T>(sql, cancellationToken, session).ConfigureAwait(false);
    }

    /// <inheritdoc cref="QueryAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static Task<List<T>> QueryAsync<T>(
        this ISqlStatementSession session, SqlInterpolatedStringHandler sql, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return session.QueryAsync<T>(new SqlStatement(sql), cancellationToken);
    }

    /// <summary>Runs the query and maps the first row, or returns <see langword="default"/> when empty.</summary>
    public static async Task<T?> QueryFirstOrDefaultAsync<T>(
        this ISqlStatementSession session, SqlStatement sql, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        sql.EnsureBuilt();
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QueryFirstOrDefaultAsync<T>(sql, cancellationToken, session).ConfigureAwait(false);
    }

    /// <inheritdoc cref="QueryFirstOrDefaultAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static Task<T?> QueryFirstOrDefaultAsync<T>(
        this ISqlStatementSession session, SqlInterpolatedStringHandler sql, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return session.QueryFirstOrDefaultAsync<T>(new SqlStatement(sql), cancellationToken);
    }

    /// <summary>
    /// Runs the query and maps the single row, or returns <see langword="default"/> when empty; throws
    /// <see cref="InvalidOperationException"/> if the query returns more than one row (a stricter
    /// get-by-key than <c>QueryFirstOrDefaultAsync</c>, which silently takes the first of many).
    /// </summary>
    public static async Task<T?> QuerySingleOrDefaultAsync<T>(
        this ISqlStatementSession session, SqlStatement sql, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        sql.EnsureBuilt();
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QuerySingleOrDefaultAsync<T>(sql, cancellationToken, session).ConfigureAwait(false);
    }

    /// <inheritdoc cref="QuerySingleOrDefaultAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static Task<T?> QuerySingleOrDefaultAsync<T>(
        this ISqlStatementSession session, SqlInterpolatedStringHandler sql, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return session.QuerySingleOrDefaultAsync<T>(new SqlStatement(sql), cancellationToken);
    }

    /// <summary>
    /// Streams the query's rows without buffering them into a list — for large exports. The session's
    /// connection is held by the enumeration; enumerate fully (or break) promptly. Leaving the enumeration before
    /// the end of the result (<c>break</c>, <c>Take</c>, an exception) cancels the command, so the server stops
    /// producing rows and the connection is free at once. Inside a transaction
    /// (<see cref="ISqlStatementSession.CurrentTransaction"/>, or an ambient <see cref="System.Transactions.Transaction"/>)
    /// it does not: PostgreSQL aborts the transaction a cancelled statement ran in, so the rest of the result is read
    /// instead; bound such a query with <c>LIMIT</c> or a keyset page.
    /// </summary>
    public static async IAsyncEnumerable<T> QueryUnbufferedAsync<T>(
        this ISqlStatementSession session, SqlStatement sql,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        sql.EnsureBuilt();
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var rows = connection.QueryUnbufferedAsync<T>(sql, session.CurrentTransaction is not null, cancellationToken, session);
        await foreach (var row in rows.ConfigureAwait(false))
            yield return row;
    }

    /// <inheritdoc cref="QueryUnbufferedAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static IAsyncEnumerable<T> QueryUnbufferedAsync<T>(
        this ISqlStatementSession session, SqlInterpolatedStringHandler sql, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return session.QueryUnbufferedAsync<T>(new SqlStatement(sql), cancellationToken);
    }

    /// <summary>
    /// Reads the query in batches of <paramref name="batchSize"/> rows through a server-side cursor in the caller's
    /// transaction (ADR-0251). Each batch is read to its end before it is handed out, so the connection is free: the loop
    /// body can write on this session, in the same transaction, between two batches. PostgreSQL only.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every batch comes from the snapshot taken when the enumeration starts: what the loop body writes into the table
    /// being read is not read back. The last batch may be smaller, and no batch is empty. The caller owns each list.
    /// </para>
    /// <para>
    /// The snapshot is held until the transaction ends and keeps vacuum from removing dead rows in the whole database.
    /// Each batch is a round trip, and the command timeout bounds each one, not the read. When nothing else runs on the
    /// session meanwhile, <see cref="QueryUnbufferedAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    /// needs no transaction; when the rows can move in SQL,
    /// <see cref="SqlInsertFromExtensions.InsertFromAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/> needs
    /// no round trip per batch.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// await foreach (var lines in db.QueryBatchesAsync&lt;ImportLine&gt;(
    ///                    $"{ImportLine.Select} WHERE import_id = {id} ORDER BY line", cancellationToken: ct))
    ///     await db.CopyInAsync(lines.Select(ToMovement), ct);
    /// </code>
    /// </example>
    /// <param name="session">The session, in a unit of work, a transaction or an ambient <c>TransactionScope</c>.</param>
    /// <param name="sql">The query.</param>
    /// <param name="batchSize">The rows of a batch, 10,000 by default.</param>
    /// <param name="cancellationToken">Cancels the statements of the enumeration.</param>
    /// <exception cref="ArgumentOutOfRangeException">The batch size is below 1; when the enumeration starts, before anything is sent.</exception>
    /// <exception cref="InvalidOperationException">No transaction is open; before anything is sent.</exception>
    /// <exception cref="NotSupportedException">The connection is not PostgreSQL's; before anything is sent.</exception>
    public static IAsyncEnumerable<IReadOnlyList<T>> QueryBatchesAsync<T>(
        this ISqlStatementSession session, SqlStatement sql, int batchSize = SqlBatches.DefaultSize,
        CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return SqlBatches.ReadAsync<T>(session, sql, batchSize, cancellationToken);
    }

    /// <inheritdoc cref="QueryBatchesAsync{T}(ISqlStatementSession, SqlStatement, int, CancellationToken)"/>
    public static IAsyncEnumerable<IReadOnlyList<T>> QueryBatchesAsync<T>(
        this ISqlStatementSession session, SqlInterpolatedStringHandler sql, int batchSize = SqlBatches.DefaultSize,
        CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return session.QueryBatchesAsync<T>(new SqlStatement(sql), batchSize, cancellationToken);
    }

    // ---- Explicit-mapper escape hatch (hand-written mappers, non-[SqlRecord] shapes) --------------

    /// <summary>Runs the query and materializes every row through <paramref name="mapper"/>.</summary>
    public static async Task<List<T>> QueryAsync<T>(
        this ISqlStatementSession session, ISqlRowMapper<T> mapper, SqlStatement sql,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(session);
        sql.EnsureBuilt();
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QueryAsync(mapper, sql, cancellationToken, session).ConfigureAwait(false);
    }

    /// <inheritdoc cref="QueryAsync{T}(ISqlStatementSession, ISqlRowMapper{T}, SqlStatement, CancellationToken)"/>
    public static Task<List<T>> QueryAsync<T>(
        this ISqlStatementSession session, ISqlRowMapper<T> mapper, SqlInterpolatedStringHandler sql,
        CancellationToken cancellationToken = default) {
        return session.QueryAsync(mapper, new SqlStatement(sql), cancellationToken);
    }

    /// <summary>Runs the query and maps the first row through <paramref name="mapper"/>, or returns
    /// <see langword="default"/> when empty.</summary>
    public static async Task<T?> QueryFirstOrDefaultAsync<T>(
        this ISqlStatementSession session, ISqlRowMapper<T> mapper, SqlStatement sql,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(session);
        sql.EnsureBuilt();
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QueryFirstOrDefaultAsync(mapper, sql, cancellationToken, session).ConfigureAwait(false);
    }

    /// <inheritdoc cref="QueryFirstOrDefaultAsync{T}(ISqlStatementSession, ISqlRowMapper{T}, SqlStatement, CancellationToken)"/>
    public static Task<T?> QueryFirstOrDefaultAsync<T>(
        this ISqlStatementSession session, ISqlRowMapper<T> mapper, SqlInterpolatedStringHandler sql,
        CancellationToken cancellationToken = default) {
        return session.QueryFirstOrDefaultAsync(mapper, new SqlStatement(sql), cancellationToken);
    }

    // ---- Writes (enlist the session's transaction) ------------------------------------------------

    /// <summary>
    /// Inserts one row via the generated full-row INSERT, enlisting the session's transaction when one is
    /// active, and returns the row as stored. A column marked <see cref="SqlGeneratedAttribute">[SqlGenerated]</see>
    /// is not sent and is read back with <c>RETURNING</c>, so the returned row carries the value the database
    /// assigned (a generated key, a default); a record without one gets the row it passed.
    /// </summary>
    public static async Task<T> InsertAsync<T>(
        this ISqlStatementSession session, T row, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        var tenant = SqlTenantRows.For<T>(session);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        return await connection.InsertAsync(row, session.CurrentTransaction, cancellationToken, tenant, session).ConfigureAwait(false);
    }

    /// <summary>
    /// Inserts every row via the generated full-row INSERT, one command per row running the provider's
    /// auto-prepared statement. With a session
    /// transaction active the batch enlists it; without one the batch runs in its own transaction (a batch is
    /// atomic on its own). <paramref name="sqlSuffix"/> is appended verbatim to the INSERT
    /// (e.g. <c>" ON CONFLICT DO NOTHING"</c>). A <see cref="SqlGeneratedAttribute">[SqlGenerated]</see> column is
    /// not sent, and nothing is read back. Returns the total affected row count. A convenience batch,
    /// not bulk COPY — for thousands of rows use
    /// <see cref="CopyInAsync{T}(ISqlStatementSession, IEnumerable{T}, CancellationToken)"/> (ADR-0174), and to update the
    /// rows that are stored use <c>UpsertManyAsync</c> (ADR-0289): a <c>DO UPDATE</c> suffix here applies to each row in
    /// turn, one insert per row.
    /// </summary>
    public static async Task<int> InsertManyAsync<T>(
        this ISqlStatementSession session, IEnumerable<T> rows, string? sqlSuffix = null,
        CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        var connection = await session.SettledConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.InsertManyAsync(rows, sqlSuffix, session.CurrentTransaction, cancellationToken,
                SqlTenantRows.For<T>(session))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Inserts every row via the generated full-row INSERT, as
    /// <see cref="InsertManyAsync{T}(ISqlStatementSession, IEnumerable{T}, string?, CancellationToken)"/> does without a
    /// suffix: <c>InsertManyAsync(rows, ct)</c>.
    /// </summary>
    public static Task<int> InsertManyAsync<T>(
        this ISqlStatementSession session, IEnumerable<T> rows, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        return session.InsertManyAsync(rows, sqlSuffix: null, cancellationToken);
    }

    /// <summary>
    /// Writes every row with PostgreSQL's binary <c>COPY … FROM STDIN</c> (ADR-0174): one statement on the session's
    /// connection, inside its transaction when one is active, streaming the rows as they are enumerated. Every column
    /// that is not <see cref="SqlGeneratedAttribute">[SqlGenerated]</see> is written with the provider conversion its
    /// parameter uses; nothing is read back, and a row that violates a constraint fails the whole copy. Returns the
    /// number of rows written.
    /// </summary>
    /// <remarks>
    /// The writer is generated under <c>[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]</c>. A record
    /// generated without it, or a connection that is not PostgreSQL's (SQLite), gets
    /// <see cref="InsertManyAsync{T}(ISqlStatementSession, IEnumerable{T}, string?, CancellationToken)"/>'s behavior
    /// instead: one command per row in one transaction.
    /// PostgreSQL refuses <c>COPY … FROM</c> on a table whose row-level security applies to the login (the forced
    /// policy of tenant rows, ADR-0190): there the rows are copied into a temporary table and moved with one
    /// <c>INSERT … SELECT</c>, which the policy checks row by row, inside the session's transaction or one of its own.
    /// </remarks>
    public static async Task<long> CopyInAsync<T>(
        this ISqlStatementSession session, IEnumerable<T> rows, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(rows);
        var tenant = SqlTenantRows.For<T>(session);
        var connection = await session.SettledConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (T.CopyIn is not { } copy || !copy.CanCopy(connection)) {
            return await connection.InsertManyAsync(rows, null, session.CurrentTransaction, cancellationToken, tenant)
                .ConfigureAwait(false);
        }

        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            if (copy.Staging is { } staging
                && await staging.CopyIfRowSecurityAsync(connection,
                    () => copy.CopyStagedAsync(connection, rows, tenant, cancellationToken), session.CurrentTransaction,
                    cancellationToken).ConfigureAwait(false) is { } staged)
                return staged;

            return tenant is null
                ? await copy.CopyAsync(connection, rows, cancellationToken).ConfigureAwait(false)
                : await copy.CopyAsync(connection, rows, tenant, cancellationToken).ConfigureAwait(false);
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes every row of a stream as
    /// <see cref="CopyInAsync{T}(ISqlStatementSession, IEnumerable{T}, CancellationToken)"/> writes a sequence's, reading
    /// the stream while it writes: an upload goes into the database without being held in memory. Returns the number of
    /// rows written.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The first row is awaited before the connection is asked for, so a stream without a row sends nothing and answers 0.
    /// From then on the call holds the connection, a snapshot and a <c>ROW EXCLUSIVE</c> lock on the table for as long as
    /// the stream takes, and the login's <c>statement_timeout</c> counts the whole copy. Cut a large or slow stream into
    /// chunks (<c>rows.Chunk(10_000)</c>), copy each into an import table, and publish that table with
    /// <see cref="SqlInsertFromExtensions.InsertFromAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>.
    /// </para>
    /// <para>
    /// When the stream throws or the token is cancelled, the call throws that exception and none of the stream's rows is
    /// stored; in a transaction the caller rolls it back. The stream must not read from this session: its connection is
    /// busy with the copy. On a connection that is not PostgreSQL's the rows are inserted in one transaction, at most one
    /// statement's rows held at a time.
    /// </para>
    /// </remarks>
    /// <param name="session">The session.</param>
    /// <param name="rows">The rows, enumerated once with <paramref name="cancellationToken"/>.</param>
    /// <param name="cancellationToken">Cancels the stream's enumeration and the copy.</param>
    public static async Task<long> CopyInAsync<T>(
        this ISqlStatementSession session, IAsyncEnumerable<T> rows, CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(rows);
        var tenant = SqlTenantRows.For<T>(session);
        var stream = rows.GetAsyncEnumerator(cancellationToken);
        await using (stream.ConfigureAwait(false)) {
            if (!await stream.MoveNextAsync().ConfigureAwait(false)) return 0;

            var connection = await session.SettledConnectionAsync(cancellationToken).ConfigureAwait(false);
            if (T.CopyIn is not { } copy || !copy.CanCopy(connection)) {
                return await connection.InsertStreamAsync(stream, null, session.CurrentTransaction, tenant, cancellationToken)
                    .ConfigureAwait(false);
            }

            var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
            try {
                if (copy.Staging is { } staging
                    && await staging.CopyIfRowSecurityAsync(connection,
                        () => copy.CopyStreamAsync(connection, stream, tenant, true, cancellationToken),
                        session.CurrentTransaction, cancellationToken).ConfigureAwait(false) is { } staged)
                    return staged;

                return await copy.CopyStreamAsync(connection, stream, tenant, false, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally {
                if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Upserts <paramref name="rows"/> in one set-based write as <paramref name="conflict"/> says (ADR-0289): the caller's
    /// SQL from <c>ON CONFLICT</c> on, over the record's insert, for a match on other columns than the key, chosen columns,
    /// a computed value or a condition. Answers the number of rows inserted and updated; all or none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The incoming row is <c>EXCLUDED</c>, the stored one the table's name; values are parameters. An <c>ORDER BY</c>
    /// before <c>ON CONFLICT</c> orders the incoming rows by their columns: order by the conflict target when two such
    /// writes may run at the same time, so that they lock the rows in one order and cannot deadlock. To match on the key and
    /// take every column, a record without a version has the generated <c>UpsertManyAsync(rows)</c>.
    /// </para>
    /// <para>
    /// On PostgreSQL, for a record generated under the Npgsql provider: one <c>INSERT … SELECT … FROM unnest(…)</c>,
    /// whatever the number of rows, or for a record with an array column a staged <c>COPY</c>. SQLite has no set-based
    /// write of many rows with one text; there <c>InsertManyAsync(rows, suffix)</c> applies a clause to each row in turn.
    /// For a tenant-scoped record a clause that updates must name the tenant column, in its target or its condition.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// // Match on a unique index, take one column, only when the incoming row is newer
    /// await db.UpsertManyAsync(readings, $"""
    ///     ORDER BY device_id, at ON CONFLICT (device_id, at) DO UPDATE
    ///     SET value = EXCLUDED.value, received_at = EXCLUDED.received_at
    ///     WHERE EXCLUDED.received_at &gt; {Reading.Table}.received_at
    ///     """, ct);
    /// </code>
    /// </example>
    /// <exception cref="ArgumentException">The clause names no <c>ON CONFLICT</c>; before anything is sent.</exception>
    /// <exception cref="DbException">
    /// Among others, two of the rows update one stored row, which PostgreSQL refuses (SQLSTATE <c>21000</c>); nothing is
    /// stored.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// The database is not PostgreSQL, or the record was generated without the Npgsql provider.
    /// </exception>
    public static ValueTask<int> UpsertManyAsync<T>(
        this ISqlStatementSession session, IEnumerable<T> rows, SqlStatement conflict,
        CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return SqlManyStatements.UpsertManyAsync(session, rows, conflict, cancellationToken);
    }

    /// <inheritdoc cref="UpsertManyAsync{T}(ISqlStatementSession, IEnumerable{T}, SqlStatement, CancellationToken)"/>
    public static ValueTask<int> UpsertManyAsync<T>(
        this ISqlStatementSession session, IEnumerable<T> rows, SqlInterpolatedStringHandler conflict,
        CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return SqlManyStatements.UpsertManyAsync(session, rows, new SqlStatement(conflict), cancellationToken);
    }

    /// <summary>
    /// Upserts a stream of rows as
    /// <see cref="UpsertManyAsync{T}(ISqlStatementSession, IEnumerable{T}, SqlStatement, CancellationToken)"/> upserts a
    /// list, without holding it: the rows are copied into a temporary table as they arrive and moved with one statement,
    /// all or none. A stream that yields no row sends nothing and answers 0.
    /// </summary>
    /// <inheritdoc cref="UpsertManyAsync{T}(ISqlStatementSession, IEnumerable{T}, SqlStatement, CancellationToken)" path="/exception"/>
    public static ValueTask<int> UpsertManyAsync<T>(
        this ISqlStatementSession session, IAsyncEnumerable<T> rows, SqlStatement conflict,
        CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return SqlManyStatements.UpsertManyAsync(session, rows, conflict, cancellationToken);
    }

    /// <inheritdoc cref="UpsertManyAsync{T}(ISqlStatementSession, IAsyncEnumerable{T}, SqlStatement, CancellationToken)"/>
    public static ValueTask<int> UpsertManyAsync<T>(
        this ISqlStatementSession session, IAsyncEnumerable<T> rows, SqlInterpolatedStringHandler conflict,
        CancellationToken cancellationToken = default)
        where T : ISqlRecord<T> {
        return SqlManyStatements.UpsertManyAsync(session, rows, new SqlStatement(conflict), cancellationToken);
    }

    /// <summary>
    /// Executes a non-query statement, enlisting the session's transaction when one is active; returns the
    /// affected row count.
    /// </summary>
    public static async Task<int> ExecuteAsync(
        this ISqlStatementSession session, SqlStatement sql, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(session);
        sql.EnsureBuilt();
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        // With a transaction active the statement enlists it; without one it runs autonomously.
        return session.CurrentTransaction is { } transaction
            ? await connection.ExecuteAsync(sql, transaction, cancellationToken, session).ConfigureAwait(false)
            : await connection.ExecuteAsync(sql, cancellationToken, session).ConfigureAwait(false);
    }

    /// <inheritdoc cref="ExecuteAsync(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static Task<int> ExecuteAsync(
        this ISqlStatementSession session, SqlInterpolatedStringHandler sql, CancellationToken cancellationToken = default) {
        return session.ExecuteAsync(new SqlStatement(sql), cancellationToken);
    }

    /// <summary>
    /// Runs the query and reads its single value: the one column of its one row, read as a SQL record's property of
    /// type <typeparamref name="T"/> reads its column (spec 0048). For a count, an aggregate or a lookup that must
    /// find its row.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="sql">The query.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">
    /// The query returns no row, more than one row or other than one column, or NULL when <typeparamref name="T"/> is
    /// not a nullable value type.
    /// </exception>
    /// <exception cref="InvalidCastException">The provider cannot read the column as <typeparamref name="T"/>.</exception>
    /// <exception cref="NotSupportedException"><typeparamref name="T"/> is <see cref="object"/>, or an enum without a storage.</exception>
    public static async Task<T> QueryValueAsync<T>(
        this ISqlStatementSession session, SqlStatement sql, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(session);
        sql.EnsureBuilt();
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        return (await connection.QueryValueAsync<T>(sql, true, cancellationToken, session).ConfigureAwait(false))!;
    }

    /// <inheritdoc cref="QueryValueAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static Task<T> QueryValueAsync<T>(
        this ISqlStatementSession session, SqlInterpolatedStringHandler sql, CancellationToken cancellationToken = default) {
        return session.QueryValueAsync<T>(new SqlStatement(sql), cancellationToken);
    }

    /// <summary>
    /// Runs the query and reads its single value, or <see langword="default"/> when it returns no row or NULL: the one
    /// column of at most one row, read as a SQL record's property of type <typeparamref name="T"/> reads its column
    /// (spec 0048). For a lookup whose row or value may be missing.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="sql">The query.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">The query returns more than one row, or other than one column.</exception>
    /// <exception cref="InvalidCastException">The provider cannot read the column as <typeparamref name="T"/>.</exception>
    /// <exception cref="NotSupportedException"><typeparamref name="T"/> is <see cref="object"/>, or an enum without a storage.</exception>
    public static async Task<T?> QueryValueOrDefaultAsync<T>(
        this ISqlStatementSession session, SqlStatement sql, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(session);
        sql.EnsureBuilt();
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QueryValueAsync<T>(sql, false, cancellationToken, session).ConfigureAwait(false);
    }

    /// <inheritdoc cref="QueryValueOrDefaultAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static Task<T?> QueryValueOrDefaultAsync<T>(
        this ISqlStatementSession session, SqlInterpolatedStringHandler sql, CancellationToken cancellationToken = default) {
        return session.QueryValueOrDefaultAsync<T>(new SqlStatement(sql), cancellationToken);
    }

    /// <summary>
    /// Runs the query and reads the one column of every row, in order, each as <see cref="QueryValueAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    /// reads it (spec 0048): an empty list when there is no row.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="sql">The query.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">
    /// The query returns other than one column, or NULL when <typeparamref name="T"/> is not a nullable value type.
    /// </exception>
    /// <exception cref="InvalidCastException">The provider cannot read the column as <typeparamref name="T"/>.</exception>
    /// <exception cref="NotSupportedException"><typeparamref name="T"/> is <see cref="object"/>, or an enum without a storage.</exception>
    public static async Task<List<T>> QueryValuesAsync<T>(
        this ISqlStatementSession session, SqlStatement sql, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(session);
        sql.EnsureBuilt();
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        return await connection.QueryValuesAsync<T>(sql, cancellationToken, session).ConfigureAwait(false);
    }

    /// <inheritdoc cref="QueryValuesAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static Task<List<T>> QueryValuesAsync<T>(
        this ISqlStatementSession session, SqlInterpolatedStringHandler sql, CancellationToken cancellationToken = default) {
        return session.QueryValuesAsync<T>(new SqlStatement(sql), cancellationToken);
    }
}
