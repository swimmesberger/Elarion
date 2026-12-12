using System.ComponentModel;
using System.Data;
using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// What the body the generator writes for a <see cref="SqlQueryAttribute">declared query</see> calls (ADR-0194):
/// the connection, the command in its provider's form, and the reads the session's own query methods make.
/// Application code never calls it.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class SqlDeclaredQueries {
    /// <summary>Opens <paramref name="connection"/> when it is closed; answers whether it did, so the query closes it.</summary>
    /// <param name="connection">The session's connection.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static ValueTask<bool> OpenAsync(DbConnection connection, CancellationToken cancellationToken) {
        return SqlKeyStatements.OpenAsync(connection, cancellationToken);
    }

    /// <summary>
    /// Creates the command in the session's transaction. An Npgsql command takes the positional text, which Npgsql sends
    /// without parsing, and its parameters unnamed in placeholder order (ADR-0193); any other takes the named text.
    /// </summary>
    /// <param name="connection">The session's connection, open.</param>
    /// <param name="session">The session.</param>
    /// <param name="namedText">The query as written, with <c>@name</c> placeholders.</param>
    /// <param name="positionalText">The query with <c>$1</c>, <c>$2</c> numbered by first appearance.</param>
    /// <param name="positional">Whether the command takes its parameters unnamed, in placeholder order.</param>
    public static DbCommand CreateCommand(DbConnection connection, ISqlStatementSession session, string namedText,
        string positionalText, out bool positional) {
        var command = connection.CreateCommand();
        positional = SqlPositionalParameters.IsNpgsql(command);
        command.CommandText = positional ? positionalText : namedText;
        if (session.CurrentTransaction is { } transaction) command.Transaction = transaction;

        return command;
    }

    /// <summary>
    /// Shows the bound command to the <see cref="SqlCommandListeners">listeners</see> as written: a positional command is
    /// given the named text and its parameters their names while they look, and its own form back afterwards.
    /// </summary>
    /// <param name="command">The bound command.</param>
    /// <param name="namedText">The query as written.</param>
    /// <param name="positional">Whether the command is positional.</param>
    /// <param name="names">The placeholder names, in the order the parameters were added.</param>
    public static void Notify(DbCommand command, string namedText, bool positional, ReadOnlySpan<string> names) {
        if (!SqlCommandListeners.Any) return;

        if (!positional) {
            SqlCommandListeners.Notify(command);
            return;
        }

        var positionalText = command.CommandText;
        var parameters = command.Parameters;
        command.CommandText = namedText;
        for (var i = 0; i < names.Length; i++) parameters[i].ParameterName = names[i];
        try {
            SqlCommandListeners.Notify(command);
        }
        finally {
            command.CommandText = positionalText;
            for (var i = 0; i < names.Length; i++) parameters[i].ParameterName = "";
        }
    }

    /// <summary>Every row the command reads, each read by <typeparamref name="T"/>'s mapping.</summary>
    /// <param name="command">The bound command.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async Task<List<T>> ReadAllAsync<T>(DbCommand command, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false)) {
            return await T.SqlMapper.ReadAllAsync(reader, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The one row the command reads, or <see langword="default"/> when it reads none.</summary>
    /// <param name="command">The bound command.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">The command reads more than one row.</exception>
    public static async Task<T?> ReadSingleOrDefaultAsync<T>(DbCommand command, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false)) {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return default;

            var result = T.SqlMapper.Read(reader);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The query returned more than one row but a single row was expected.");

            return result;
        }
    }

    /// <summary>Executes the command; answers the number of rows it changed.</summary>
    /// <param name="command">The bound command.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static Task<int> ExecuteAsync(DbCommand command, CancellationToken cancellationToken) {
        return command.ExecuteNonQueryAsync(cancellationToken);
    }
}
