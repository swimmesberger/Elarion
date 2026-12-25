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
    public static async Task<T> RunAsync<T>(
        this ISqlStatementSession session, SqlQuery<T> query, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(session);
        var definition = query.Definition;
        var connection = await session.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        definition.ThrowUnlessBindable(connection);
        var opened = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var command = definition.CreateCommand(connection, session.CurrentTransaction, query.Values);
            await using (command.ConfigureAwait(false)) {
                if (definition.Read is not { } read)
                    // The definition allows this for an int alone; the JIT drops the box of this cast.
                    return (T)(object)await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken)
                    .ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    return await read(reader, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally {
            if (opened) await connection.CloseAsync().ConfigureAwait(false);
        }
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
    public static async Task RunAsync(
        this ISqlStatementSession session, SqlQuery query, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(session);
        var definition = query.Definition;
        var connection = await session.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        definition.ThrowUnlessBindable(connection);
        var opened = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var command = definition.CreateCommand(connection, session.CurrentTransaction, query.Values);
            await using (command.ConfigureAwait(false)) {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally {
            if (opened) await connection.CloseAsync().ConfigureAwait(false);
        }
    }
}
