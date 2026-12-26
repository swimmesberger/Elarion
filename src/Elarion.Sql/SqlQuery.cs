using System.ComponentModel;

namespace Elarion.Sql;

/// <summary>
/// A <see cref="SqlQueryAttribute">declared query</see> with the values it was called with, and nothing sent yet
/// (ADR-0194). <see cref="SqlQueryExtensions.RunAsync{T}"/> runs it on a session; <see cref="SqlBatch.Add{T}"/> adds it to a
/// statement batch. It holds values alone, so it may be run again, on any session. An array is
/// not copied: do not change it before the query has run, or pass a copy, <c>OfIds(ids.ToArray())</c>.
/// </summary>
/// <typeparam name="T">What the query answers.</typeparam>
/// <example>
/// <code>
/// var orders = await db.RunAsync(OpenOrders(customerId), ct);
/// </code>
/// </example>
public readonly struct SqlQuery<T> {
    private readonly SqlQueryDefinition<T>? _definition;

    /// <summary>What the generated body of a declared query calls. Application code never does.</summary>
    /// <param name="definition">The query's definition.</param>
    /// <param name="values">The values, in the order of the definition's parameters, as the provider binds them.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public SqlQuery(SqlQueryDefinition<T> definition, params ReadOnlySpan<object?> values) {
        _definition = definition;
        Values = new SqlQueryValues(values);
    }

    internal SqlQueryDefinition<T> Definition => _definition ?? throw SqlQueryValues.NotDeclared();

    internal SqlQueryValues Values { get; }

    /// <summary>
    /// The query's method and its SQL with placeholders, never the values, so a log or an error cannot leak them.
    /// </summary>
    public override string ToString() {
        return _definition is null ? "" : _definition.Describe(Values);
    }
}

/// <summary>
/// A <see cref="SqlQueryAttribute">declared query</see> that answers nothing, with the values it was called with, and nothing
/// sent yet: what <see cref="SqlQuery{T}"/> is for a query with an answer.
/// </summary>
public readonly struct SqlQuery {
    private readonly SqlQueryDefinition? _definition;

    /// <summary>What the generated body of a declared query calls. Application code never does.</summary>
    /// <param name="definition">The query's definition.</param>
    /// <param name="values">The values, in the order of the definition's parameters, as the provider binds them.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public SqlQuery(SqlQueryDefinition definition, params ReadOnlySpan<object?> values) {
        _definition = definition;
        Values = new SqlQueryValues(values);
    }

    internal SqlQueryDefinition Definition => _definition ?? throw SqlQueryValues.NotDeclared();

    internal SqlQueryValues Values { get; }

    /// <inheritdoc cref="SqlQuery{T}.ToString"/>
    public override string ToString() {
        return _definition is null ? "" : _definition.Describe(Values);
    }
}

/// <summary>
/// The values of a query. ADO.NET takes each as an object, so the box made here is the one the parameter holds; the first
/// four need no array.
/// </summary>
internal readonly struct SqlQueryValues {
    private const int Inline = 4;

    private readonly object? _first;
    private readonly object? _second;
    private readonly object? _third;
    private readonly object? _fourth;
    private readonly object?[]? _rest;

    public SqlQueryValues(ReadOnlySpan<object?> values) {
        if (values.Length > 0) _first = values[0];
        if (values.Length > 1) _second = values[1];
        if (values.Length > 2) _third = values[2];
        if (values.Length > 3) _fourth = values[3];
        if (values.Length > Inline) _rest = values[Inline..].ToArray();
    }

    public object? this[int index] => index switch {
        0 => _first,
        1 => _second,
        2 => _third,
        3 => _fourth,
        _ => _rest![index - Inline]
    };

    public static InvalidOperationException NotDeclared() {
        return new InvalidOperationException(
            "The SqlQuery is empty: it comes from calling a method declared with [SqlQuery], not from default or new().");
    }
}
