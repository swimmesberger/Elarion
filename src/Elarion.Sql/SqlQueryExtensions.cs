using System.Data;
using System.Data.Common;

namespace Elarion.Sql;

/// <summary>Runs a <see cref="SqlQueryAttribute">declared query</see> on a session of the SQL tier (ADR-0194).</summary>
public static class SqlQueryExtensions {
    /// <summary>
    /// Runs <paramref name="query"/> on the session's connection, in its open transaction, and answers what its declaration
    /// says. A closed connection is opened and closed again.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="query">What the declared query's method answered.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <exception cref="InvalidOperationException">
    /// The statement returned no row, or more than one, where the answer is one; or the query is empty.
    /// </exception>
    /// <exception cref="NotSupportedException">The query binds an array, and the provider has none.</exception>
    /// <exception cref="DbException">The statement failed in the database.</exception>
    public static Task<T> RunAsync<T>(
        this ISqlStatementSession session, SqlQuery<T> query, CancellationToken cancellationToken = default) {
        return StartAsync(session, query.Definition, query.Definition.Read, query.Values, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="query"/>, which answers nothing, on the session's connection and in its open transaction. A closed
    /// connection is opened and closed again.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="query">What the declared query's method answered.</param>
    /// <param name="cancellationToken">Cancels the statement.</param>
    /// <exception cref="InvalidOperationException">The query is empty.</exception>
    /// <exception cref="NotSupportedException">The query binds an array, and the provider has none.</exception>
    /// <exception cref="DbException">The statement failed in the database.</exception>
    public static Task RunAsync(
        this ISqlStatementSession session, SqlQuery query, CancellationToken cancellationToken = default) {
        return StartAsync<int>(session, query.Definition, read: null, query.Values, cancellationToken);
    }

    // The values are the largest part of a query, and an async method keeps what it was given while it waits. On a connection
    // that is open, as a unit of work's is, the command takes them over before anything waits.
    private static Task<T> StartAsync<T>(ISqlStatementSession session, SqlQueryDefinition definition,
        Func<DbDataReader, CancellationToken, ValueTask<T>>? read, SqlQueryValues values, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(session);
        var pending = session.ConnectionToRunAsync(cancellationToken);
        if (!pending.IsCompletedSuccessfully)
            return OpenAndRunAsync(session, pending, definition, read, values, cancellationToken);

        var connection = pending.Result;
        return connection.State == ConnectionState.Open
            ? ExecuteAsync(session, definition.CreateCommand(connection, session.CurrentTransaction, values), read, cancellationToken)
            : OpenAndRunAsync(session, new ValueTask<DbConnection>(connection), definition, read, values, cancellationToken);
    }

    private static async Task<T> OpenAndRunAsync<T>(ISqlStatementSession session, ValueTask<DbConnection> pending,
        SqlQueryDefinition definition, Func<DbDataReader, CancellationToken, ValueTask<T>>? read, SqlQueryValues values,
        CancellationToken cancellationToken) {
        var connection = await pending.ConfigureAwait(false);
        var opened = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var command = definition.CreateCommand(connection, session.CurrentTransaction, values);
            return await ExecuteAsync(session, command, read, cancellationToken).ConfigureAwait(false);
        }
        finally {
            if (opened) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    // Disposes the command. Without a read the answer is the number of rows changed, and T is int.
    private static async Task<T> ExecuteAsync<T>(ISqlStatementSession session, DbCommand command,
        Func<DbDataReader, CancellationToken, ValueTask<T>>? read, CancellationToken cancellationToken) {
        await using (command.ConfigureAwait(false)) {
            // The JIT drops the box of this cast.
            if (read is null)
                return (T)(object)await command.ExecuteNonQueryAsync(session, cancellationToken).ConfigureAwait(false);

            var reader = await command.ExecuteReaderAsync(session, CommandBehavior.SingleResult, cancellationToken)
                .ConfigureAwait(false);
            await using (reader.ConfigureAwait(false)) {
                return await read(reader, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
