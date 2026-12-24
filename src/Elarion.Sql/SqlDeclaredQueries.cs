using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;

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
        var command = CreateCommand(connection, namedText, positionalText, out positional);
        if (session.CurrentTransaction is { } transaction) command.Transaction = transaction;

        return command;
    }

    /// <summary>
    /// Creates the command of a query in a <see cref="SqlBatch"/>, in the same form; the batch sets its transaction.
    /// </summary>
    /// <param name="connection">The session's connection, open.</param>
    /// <param name="namedText">The query as written, with <c>@name</c> placeholders.</param>
    /// <param name="positionalText">The query with <c>$1</c>, <c>$2</c> numbered by first appearance.</param>
    /// <param name="positional">Whether the command takes its parameters unnamed, in placeholder order.</param>
    public static DbCommand CreateCommand(DbConnection connection, string namedText, string positionalText,
        out bool positional) {
        var command = connection.CreateCommand();
        positional = SqlPositionalParameters.IsNpgsql(command);
        command.CommandText = positional ? positionalText : namedText;
        return command;
    }

    /// <summary>Adds the query to <paramref name="batch"/>; its answer is read from its result (spec 0103).</summary>
    /// <param name="batch">The batch.</param>
    /// <param name="namedText">The query as written, or the query variant its values chose.</param>
    /// <param name="createCommand">Creates the bound command on the batch's connection when the batch runs.</param>
    /// <param name="read">Reads the answer from the reader, which stands before the first row of the query's result.</param>
    /// <exception cref="InvalidOperationException">The batch has run.</exception>
    public static SqlBatchResult<T> AddToBatch<T>(SqlBatch batch, string namedText,
        Func<DbConnection, DbCommand> createCommand, Func<DbDataReader, CancellationToken, ValueTask<T>> read) {
        ArgumentNullException.ThrowIfNull(batch);
        return batch.AddBuilt(new SqlDeclaredStatement(namedText, createCommand), read);
    }

    /// <summary>Adds the query to <paramref name="batch"/>; its answer is the number of rows it changed (spec 0103).</summary>
    /// <param name="batch">The batch.</param>
    /// <param name="namedText">The query as written, or the query variant its values chose.</param>
    /// <param name="createCommand">Creates the bound command on the batch's connection when the batch runs.</param>
    /// <exception cref="InvalidOperationException">The batch has run.</exception>
    public static SqlBatchResult<int> AddToBatch(SqlBatch batch, string namedText,
        Func<DbConnection, DbCommand> createCommand) {
        ArgumentNullException.ThrowIfNull(batch);
        return batch.AddBuilt<int>(new SqlDeclaredStatement(namedText, createCommand), read: null);
    }

    /// <summary>
    /// Refuses a provider without array parameters (spec 0102), before the query runs and whatever the values are: an allow-list of PostgreSQL through Npgsql, like <see cref="SqlArray"/>'s.
    /// </summary>
    /// <param name="connection">The session's connection.</param>
    /// <param name="query">The declared query, as its type and its method.</param>
    /// <param name="parameter">Its array parameter.</param>
    /// <exception cref="NotSupportedException">The provider binds no array.</exception>
    public static void RequireArrayParameters(DbConnection connection, string query, string parameter) {
        if (SqlProviderDetection.IsNpgsql(connection)) return;

        throw new NotSupportedException(
            $"The declared query '{query}' binds the array parameter '{parameter}', but the ADO.NET provider behind "
            + $"'{connection.GetType().FullName}' has no array parameters (they are supported on PostgreSQL through "
            + "Npgsql). Write it as an interpolated statement with an IN list instead: 'WHERE id IN {ids}'.");
    }

    /// <summary>
    /// The array an array parameter binds (spec 0102), its elements bound as they are: a <c>T[]</c> by reference, any
    /// other collection copied once.
    /// </summary>
    /// <param name="values">The collection, or <see langword="null"/>, which binds NULL.</param>
    public static object ArrayValue<T>(IReadOnlyCollection<T>? values) {
        return values switch {
            null => DBNull.Value,
            T[] array => array,
            _ => values.ToArray()
        };
    }

    /// <summary>
    /// The array an array parameter binds (spec 0102), each element converted as a column of its type binds it.
    /// </summary>
    /// <param name="values">The collection, or <see langword="null"/>, which binds NULL.</param>
    /// <param name="convert">The value the provider binds for an element.</param>
    public static object ArrayValue<T, TProvider>(IReadOnlyCollection<T>? values, Converter<T, TProvider> convert) {
        if (values is null) return DBNull.Value;
        if (values is T[] array) return Array.ConvertAll(array, convert);

        var converted = new TProvider[values.Count];
        var next = 0;
        foreach (var value in values) converted[next++] = convert(value);

        return converted;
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
            return await ReadAllAsync<T>(reader, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Every row of the result, each read by <typeparamref name="T"/>'s mapping.</summary>
    /// <param name="reader">The reader, before the first row.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static ValueTask<List<T>> ReadAllAsync<T>(DbDataReader reader, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        return new ValueTask<List<T>>(T.SqlMapper.ReadAllAsync(reader, cancellationToken));
    }

    /// <summary>The one row the command reads, or <see langword="default"/> when it reads none.</summary>
    /// <param name="command">The bound command.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">The command reads more than one row.</exception>
    public static async Task<T?> ReadSingleOrDefaultAsync<T>(DbCommand command, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false)) {
            return await ReadSingleOrDefaultAsync<T>(reader, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The one row of the result, or <see langword="default"/> when it has none.</summary>
    /// <param name="reader">The reader, before the first row.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">The result has more than one row.</exception>
    public static ValueTask<T?> ReadSingleOrDefaultAsync<T>(DbDataReader reader, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        return SqlRowReader.ReadSingleOrDefaultAsync(reader, T.SqlMapper, cancellationToken);
    }

    /// <summary>The one row the command reads (spec 0047, FR-017).</summary>
    /// <param name="command">The bound command.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">The command reads no row, or more than one.</exception>
    public static async Task<T> ReadOneAsync<T>(DbCommand command, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false)) {
            return await ReadOneAsync<T>(reader, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The one row of the result (spec 0047, FR-017).</summary>
    /// <param name="reader">The reader, before the first row.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">The result has no row, or more than one.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<T> ReadOneAsync<T>(DbDataReader reader, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException(
                "The query returned no row but a single row was expected; answer a nullable type when the row may be missing.");

        var result = T.SqlMapper.Read(reader);
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The query returned more than one row but a single row was expected.");

        return result;
    }

    /// <summary>The one row the command reads into a struct record, or null when it reads none (spec 0047).</summary>
    /// <param name="command">The bound command.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">The command reads more than one row.</exception>
    public static async Task<T?> ReadOneOrNullAsync<T>(DbCommand command, CancellationToken cancellationToken)
        where T : struct, ISqlRecord<T> {
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false)) {
            return await ReadOneOrNullAsync<T>(reader, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The one row of the result read into a struct record, or null when it has none (spec 0047).</summary>
    /// <param name="reader">The reader, before the first row.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">The result has more than one row.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<T?> ReadOneOrNullAsync<T>(DbDataReader reader, CancellationToken cancellationToken)
        where T : struct, ISqlRecord<T> {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;

        var result = T.SqlMapper.Read(reader);
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The query returned more than one row but a single row was expected.");

        return result;
    }

    /// <summary>
    /// The single value the command reads (spec 0047), as <c>QueryValueAsync</c> reads it, or with
    /// <paramref name="orDefault"/> as <c>QueryValueOrDefaultAsync</c> does.
    /// </summary>
    /// <param name="command">The bound command.</param>
    /// <param name="orDefault">Whether no row and NULL answer <see langword="default"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async Task<T?> ReadValueAsync<T>(DbCommand command, bool orDefault, CancellationToken cancellationToken) {
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false)) {
            return await ReadValueAsync<T>(reader, orDefault, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The single value of the result (spec 0047), read as the overload over a command reads it.</summary>
    /// <param name="reader">The reader, before the first row.</param>
    /// <param name="orDefault">Whether no row and NULL answer <see langword="default"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static ValueTask<T?> ReadValueAsync<T>(DbDataReader reader, bool orDefault, CancellationToken cancellationToken) {
        return new ValueTask<T?>(SqlValueReader.ReadOneAsync<T>(reader, orDefault, cancellationToken));
    }

    /// <summary>The single value of every row the command reads (spec 0047), as <c>QueryValuesAsync</c> reads them.</summary>
    /// <param name="command">The bound command.</param>
    /// <param name="nullable">Whether NULL is <see langword="default"/>: the element type is annotated nullable.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async Task<List<T>> ReadValuesAsync<T>(DbCommand command, bool nullable, CancellationToken cancellationToken) {
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false)) {
            return await ReadValuesAsync<T>(reader, nullable, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The single value of every row of the result (spec 0047), as <c>QueryValuesAsync</c> reads them.</summary>
    /// <param name="reader">The reader, before the first row.</param>
    /// <param name="nullable">Whether NULL is <see langword="default"/>: the element type is annotated nullable.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static ValueTask<List<T>> ReadValuesAsync<T>(DbDataReader reader, bool nullable, CancellationToken cancellationToken) {
        return new ValueTask<List<T>>(SqlValueReader.ReadAllAsync<T>(reader, nullable, cancellationToken));
    }

    /// <summary>
    /// Every row the command reads into the plain row type <typeparamref name="T"/> (spec 0047), by the reader the
    /// generator writes for it.
    /// </summary>
    /// <param name="command">The bound command.</param>
    /// <param name="read">Reads one row, given the ordinal of each member's column.</param>
    /// <param name="members">The members, in the order of <paramref name="read"/>'s ordinals.</param>
    /// <param name="columns">Each member's name in snake_case, which its column may also be named.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">A member has no column, or a column no member.</exception>
    public static async Task<List<T>> ReadRowsAsync<T>(DbCommand command, Func<DbDataReader, int[], T> read,
        string[] members, string[] columns, CancellationToken cancellationToken) {
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false)) {
            return await ReadRowsAsync(reader, read, members, columns, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Every row of the result read into the plain row type <typeparamref name="T"/> (spec 0047).</summary>
    /// <param name="reader">The reader, before the first row.</param>
    /// <param name="read">Reads one row, given the ordinal of each member's column.</param>
    /// <param name="members">The members, in the order of <paramref name="read"/>'s ordinals.</param>
    /// <param name="columns">Each member's name in snake_case, which its column may also be named.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">A member has no column, or a column no member.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<List<T>> ReadRowsAsync<T>(DbDataReader reader, Func<DbDataReader, int[], T> read,
        string[] members, string[] columns, CancellationToken cancellationToken) {
        var ordinals = Ordinals(reader, typeof(T), members, columns);
        var rows = new List<T>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) rows.Add(read(reader, ordinals));

        return rows;
    }

    /// <summary>
    /// The one row the command reads into the plain row type <typeparamref name="T"/> (spec 0047); with
    /// <paramref name="orDefault"/>, <see langword="default"/> when it reads none.
    /// </summary>
    /// <param name="command">The bound command.</param>
    /// <param name="read">Reads one row, given the ordinal of each member's column.</param>
    /// <param name="members">The members, in the order of <paramref name="read"/>'s ordinals.</param>
    /// <param name="columns">Each member's name in snake_case, which its column may also be named.</param>
    /// <param name="orDefault">Whether no row answers <see langword="default"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">A member has no column, a column no member, no row refused, or more than one.</exception>
    public static async Task<T?> ReadRowAsync<T>(DbCommand command, Func<DbDataReader, int[], T> read,
        string[] members, string[] columns, bool orDefault, CancellationToken cancellationToken) {
        var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false)) {
            return await ReadRowAsync(reader, read, members, columns, orDefault, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The one row of the result read into the plain row type <typeparamref name="T"/> (spec 0047); with
    /// <paramref name="orDefault"/>, <see langword="default"/> when it has none.
    /// </summary>
    /// <param name="reader">The reader, before the first row.</param>
    /// <param name="read">Reads one row, given the ordinal of each member's column.</param>
    /// <param name="members">The members, in the order of <paramref name="read"/>'s ordinals.</param>
    /// <param name="columns">Each member's name in snake_case, which its column may also be named.</param>
    /// <param name="orDefault">Whether no row answers <see langword="default"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">A member has no column, a column no member, no row refused, or more than one.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<T?> ReadRowAsync<T>(DbDataReader reader, Func<DbDataReader, int[], T> read,
        string[] members, string[] columns, bool orDefault, CancellationToken cancellationToken) {
        var ordinals = Ordinals(reader, typeof(T), members, columns);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
            if (orDefault) return default;

            throw new InvalidOperationException(
                "The query returned no row but a single row was expected; answer a nullable type when the row may be missing.");
        }

        var row = read(reader, ordinals);
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The query returned more than one row but a single row was expected.");

        return row;
    }

    /// <summary>
    /// A column of a plain row (spec 0047), read as <c>QueryValueAsync</c> reads a value: NULL is
    /// <see langword="default"/> when <paramref name="nullable"/>, and otherwise throws unless the type is a nullable
    /// value type.
    /// </summary>
    /// <param name="reader">The reader, on a row.</param>
    /// <param name="ordinal">The column.</param>
    /// <param name="nullable">Whether the member is annotated nullable.</param>
    public static T ReadColumn<T>(DbDataReader reader, int ordinal, bool nullable) {
        return SqlValueReader.ReadColumn<T>(reader, ordinal, nullable);
    }

    // Each member's column, matched by the member's name or its snake_case, ignoring case; strict both ways (FR-011,
    // FR-012, FR-016), before any row is read.
    private static int[] Ordinals(DbDataReader reader, Type type, string[] members, string[] columns) {
        var ordinals = new int[members.Length];
        Array.Fill(ordinals, -1);
        for (var i = 0; i < reader.FieldCount; i++) {
            var name = reader.GetName(i);
            var member = -1;
            for (var m = 0; m < members.Length && member < 0; m++)
                if (string.Equals(name, members[m], StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, columns[m], StringComparison.OrdinalIgnoreCase))
                    member = m;

            if (member < 0)
                throw new InvalidOperationException(
                    $"The query's result column '{name}' is read into no member of '{type}'; select only the columns it "
                    + "reads, or name the column after a member with AS.");
            if (ordinals[member] >= 0)
                throw new InvalidOperationException(
                    $"The query's result columns '{reader.GetName(ordinals[member])}' and '{name}' are both read into "
                    + $"'{type}.{members[member]}'.");

            ordinals[member] = i;
        }

        for (var m = 0; m < members.Length; m++)
            if (ordinals[m] < 0)
                throw new InvalidOperationException(
                    $"The query's result has no column '{columns[m]}' for '{type}.{members[m]}'; select the column, or "
                    + "name it after the member with AS.");

        return ordinals;
    }

    /// <summary>Executes the command; answers the number of rows it changed.</summary>
    /// <param name="command">The bound command.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static Task<int> ExecuteAsync(DbCommand command, CancellationToken cancellationToken) {
        return command.ExecuteNonQueryAsync(cancellationToken);
    }
}
