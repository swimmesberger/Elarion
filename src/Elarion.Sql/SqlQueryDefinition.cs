using System.ComponentModel;
using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// What the generator knows of a <see cref="SqlQueryAttribute">declared query</see> (ADR-0194), one object per query: its
/// text in both forms, how each value is bound, and, in <see cref="SqlQueryDefinition{T}"/>, how its answer is read.
/// Generated code creates it; application code never does. It is a base class for <see cref="SqlQueryDefinition{T}"/> alone
/// and has no member to override.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public class SqlQueryDefinition {
    private readonly string _name;
    private readonly SqlQueryParameter[] _parameters;
    private readonly SqlQueryText[] _texts;
    private readonly int[] _guards;
    private readonly string? _arrayParameter;

    /// <summary>Creates the definition of a query that answers nothing.</summary>
    /// <param name="name">The query, as its type and its method.</param>
    /// <param name="parameters">The parameters, in the method's order.</param>
    /// <param name="texts">
    /// The query's one text, or its query variants (spec 0044), each at the index whose bit <c>i</c> is set when the value of
    /// <c>guards[i]</c> is not null.
    /// </param>
    /// <param name="guards">The indexes of the parameters an optional filter tests; empty without variants.</param>
    /// <param name="arrayParameter">A parameter bound as an array, which not every provider has; null without one.</param>
    public SqlQueryDefinition(string name, SqlQueryParameter[] parameters, SqlQueryText[] texts, int[] guards,
        string? arrayParameter) {
        _name = name;
        _parameters = parameters;
        _texts = texts;
        _guards = guards;
        _arrayParameter = arrayParameter;
    }

    /// <summary>The query as written, or the variant the values choose.</summary>
    internal string TextOf(in SqlQueryValues values) {
        return VariantOf(in values).Named;
    }

    internal string Describe(in SqlQueryValues values) {
        return _name + ": " + TextOf(in values);
    }

    /// <summary>
    /// Refuses a provider without array parameters (spec 0102), before the query runs and whatever the values are: an
    /// allow-list of PostgreSQL through Npgsql, like <see cref="SqlArray"/>'s.
    /// </summary>
    private void ThrowUnlessBindable(DbConnection connection) {
        if (_arrayParameter is null || SqlProviderDetection.IsNpgsql(connection)) return;

        throw new NotSupportedException(
            $"The declared query '{_name}' binds the array parameter '{_arrayParameter}', but the ADO.NET provider behind "
            + $"'{connection.GetType().FullName}' has no array parameters (they are supported on PostgreSQL through "
            + "Npgsql). Write it as an interpolated statement with an IN list instead: 'WHERE id IN {ids}'.");
    }

    /// <summary>
    /// Creates the bound command, on a provider that can bind it, and shows it to the listeners. An Npgsql command takes the
    /// positional text, which Npgsql sends without parsing, and its parameters unnamed in placeholder order (ADR-0193); any
    /// other takes the named text.
    /// </summary>
    internal DbCommand CreateCommand(DbConnection connection, DbTransaction? transaction, in SqlQueryValues values) {
        ThrowUnlessBindable(connection);
        var text = VariantOf(in values);
        var command = connection.CreateCommand();
        try {
            var positional = SqlPositionalParameters.IsNpgsql(command);
            command.CommandText = positional ? text.Positional : text.Named;
            if (transaction is not null) command.Transaction = transaction;

            foreach (var index in text.Parameters) {
                var definition = _parameters[index];
                var value = values[index];
                var parameter = command.CreateParameter();
                if (!positional) parameter.ParameterName = definition.PlaceholderName;
                definition.SetType?.Invoke(parameter, value);
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }

            Notify(command, text, positional);
            return command;
        }
        catch {
            command.Dispose();
            throw;
        }
    }

    private SqlQueryText VariantOf(in SqlQueryValues values) {
        var variant = 0;
        for (var i = 0; i < _guards.Length; i++)
            if (values[_guards[i]] is not (null or DBNull))
                variant |= 1 << i;

        return _texts[variant];
    }

    // The listeners see the query as written: a positional command is given the named text and its parameters their names
    // while they look, and its own form back afterwards.
    private void Notify(DbCommand command, SqlQueryText text, bool positional) {
        if (!SqlCommandListeners.Any) return;

        if (!positional) {
            SqlCommandListeners.Notify(command);
            return;
        }

        var parameters = command.Parameters;
        command.CommandText = text.Named;
        for (var i = 0; i < text.Parameters.Length; i++)
            parameters[i].ParameterName = _parameters[text.Parameters[i]].Name;
        try {
            SqlCommandListeners.Notify(command);
        }
        finally {
            command.CommandText = text.Positional;
            for (var i = 0; i < text.Parameters.Length; i++) parameters[i].ParameterName = "";
        }
    }
}

/// <summary>The definition of a declared query that answers <typeparamref name="T"/>.</summary>
/// <typeparam name="T">What the query answers.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlQueryDefinition<T> : SqlQueryDefinition {
    /// <summary>Creates the definition of a query with an answer.</summary>
    /// <param name="name">The query, as its type and its method.</param>
    /// <param name="parameters">The parameters, in the method's order.</param>
    /// <param name="texts">The query's text, or its variants, as the base class takes them.</param>
    /// <param name="guards">The indexes of the parameters an optional filter tests; empty without variants.</param>
    /// <param name="arrayParameter">A parameter bound as an array; null without one.</param>
    /// <param name="read">
    /// Reads the answer from the reader, which stands before the first row; null when the answer is the number of rows
    /// changed, and then <typeparamref name="T"/> is <see cref="int"/>.
    /// </param>
    public SqlQueryDefinition(string name, SqlQueryParameter[] parameters, SqlQueryText[] texts, int[] guards,
        string? arrayParameter, Func<DbDataReader, CancellationToken, ValueTask<T>>? read)
        : base(name, parameters, texts, guards, arrayParameter) {
        if (read is null && typeof(T) != typeof(int))
            throw new ArgumentNullException(nameof(read), "Only the number of rows changed, an int, is answered without a read.");

        Read = read;
    }

    internal Func<DbDataReader, CancellationToken, ValueTask<T>>? Read { get; }
}

/// <summary>One fixed text of a declared query: as written, or one of its query variants.</summary>
/// <param name="named">The text with <c>@name</c> placeholders.</param>
/// <param name="positional">The text with <c>$1</c>, <c>$2</c> numbered by first appearance.</param>
/// <param name="parameters">The index of the parameter each number stands for.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlQueryText(string named, string positional, int[] parameters) {
    internal string Named { get; } = named;

    internal string Positional { get; } = positional;

    internal int[] Parameters { get; } = parameters;
}

/// <summary>A parameter of a declared query: its name, and what its value alone does not tell the provider.</summary>
/// <param name="name">The parameter, as the method names it.</param>
/// <param name="setType">
/// Sets the type the parameter is sent with, given its value; null when the value says it all.
/// </param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlQueryParameter(string name, Action<DbParameter, object?>? setType = null) {
    internal string Name { get; } = name;

    internal string PlaceholderName { get; } = "@" + name;

    internal Action<DbParameter, object?>? SetType { get; } = setType;
}
