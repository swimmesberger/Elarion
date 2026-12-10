namespace Elarion.Sql;

/// <summary>
/// Loads the children of a set of parents with one statement by the parents' keys, and groups them by parent
/// (ADR-0157): the default of Rails' <c>includes</c> and Laravel's <c>with</c>, without a navigation property. The
/// foreign key is the one a child record declares with <see cref="SqlForeignKeyAttribute">[SqlForeignKey]</see>,
/// generated as <c>{Record}.ForeignKeys.{Name}</c>.
/// </summary>
/// <remarks>
/// <para>
/// One statement per call, whatever the number of parents: on PostgreSQL <c>WHERE order_id = ANY(@order_id)</c>,
/// elsewhere an expanded <c>IN</c> list. No parent, no statement. The children come in the order of their key when the
/// child record has one. A level deeper is one more call with the children as parents.
/// </para>
/// <para>
/// Every child of every parent is loaded, so this fits a page of parents; for one parent with its children in one
/// statement, aggregate them into a <see cref="SqlJsonAttribute">[SqlJson]</see> column with <c>json_agg</c>. A filter
/// or an ordering of the children is a statement of your own, grouped with
/// <see cref="SqlForeignKey{TChild, TParent, TParentKey}.Group"/>.
/// </para>
/// </remarks>
public static class SqlChildrenExtensions {
    /// <summary>Loads the children of <paramref name="parents"/> by <paramref name="foreignKey"/>, grouped by parent.</summary>
    /// <example>
    /// <code>
    /// List&lt;Order&gt; orders = await db.QueryAsync&lt;Order&gt;($"{Order.Select} WHERE customer = {customer} LIMIT 50", ct);
    /// var lines = await db.FindChildrenAsync(OrderLine.ForeignKeys.Order, orders, ct);
    /// return orders.Select(order => new OrderView(order, lines.Of(order))).ToList();
    /// </code>
    /// </example>
    public static ValueTask<SqlChildren<TParent, TParentKey, TChild>> FindChildrenAsync<TChild, TParent, TParentKey>(
        this ISqlStatementSession session, SqlForeignKey<TChild, TParent, TParentKey> foreignKey, IEnumerable<TParent> parents,
        CancellationToken cancellationToken = default)
        where TChild : ISqlRecord<TChild>
        where TParent : ISqlKeyedRecord<TParent, TParentKey>
        where TParentKey : struct {
        ArgumentNullException.ThrowIfNull(parents);
        var keys = parents.TryGetNonEnumeratedCount(out var count) ? new List<TParentKey>(count) : [];
        foreach (var parent in parents) keys.Add(TParent.KeyOf(parent));

        return FindChildrenAsync(session, foreignKey, keys, cancellationToken);
    }

    /// <summary>Loads the children of the parents with <paramref name="parentKeys"/> by <paramref name="foreignKey"/>, grouped by parent.</summary>
    /// <example>
    /// <code>
    /// var lines = await db.FindChildrenAsync(OrderLine.ForeignKeys.Order, Order.ByKeys(command.OrderIds), ct);
    /// </code>
    /// </example>
    public static async ValueTask<SqlChildren<TParent, TParentKey, TChild>> FindChildrenAsync<TChild, TParent, TParentKey>(
        this ISqlStatementSession session, SqlForeignKey<TChild, TParent, TParentKey> foreignKey,
        IEnumerable<TParentKey> parentKeys, CancellationToken cancellationToken = default)
        where TChild : ISqlRecord<TChild>
        where TParent : ISqlKeyedRecord<TParent, TParentKey>
        where TParentKey : struct {
        ArgumentNullException.ThrowIfNull(foreignKey);
        var children = await SqlKeyStatements
            .FindManyAsync<TChild, TParentKey>(session, parentKeys, foreignKey, cancellationToken)
            .ConfigureAwait(false);
        return foreignKey.Group(children);
    }
}
