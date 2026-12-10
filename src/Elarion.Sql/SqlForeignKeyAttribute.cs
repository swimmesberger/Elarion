namespace Elarion.Sql;

/// <summary>
/// Marks a property of a <see cref="SqlRecordAttribute">[SqlRecord]</see> type as a foreign-key column: it holds the
/// key of a row of <paramref name="parent"/>, a record of the same project with a
/// <see cref="SqlKeyAttribute">[SqlKey]</see> (ADR-0157). The generator then loads the children of a set of parents
/// with one statement by the parents' keys, and groups them by parent:
/// <c>db.FindChildrenAsync(OrderLine.ForeignKeys.Order, orders, ct)</c>.
/// </summary>
/// <remarks>
/// <para>
/// The property has the type of the parent's key property, nullable or not, and stores it the same way (an enum by
/// the same rule, a converted type through the same converter), so a strongly typed id of the parent's key is the
/// type its foreign keys share. A parent with a composite key is referenced by one marked property per key column,
/// in the key's order, with the same <see cref="Name"/>. With a schema snapshot in the project, the build also checks
/// that the column's type is the type of the parent's key column. A misplaced or mistyped attribute is
/// <c>ELSQL035</c>, a column type that differs from the key column's is <c>ELSQL036</c>.
/// </para>
/// <para>
/// Nothing is loaded by itself: there is no navigation property and no lazy loading. The generated
/// <c>{Record}.ForeignKeys.{Name}</c> is what a handler passes to <c>FindChildrenAsync</c>, or to its <c>Group</c>
/// to group children it loaded with a statement of its own.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [SqlRecord("order_lines")]
/// public sealed partial record OrderLine {
///     [SqlKey] public required Guid Id { get; init; }
///     [SqlForeignKey(typeof(Order))] public required Guid OrderId { get; init; }
///     public required string Sku { get; init; }
/// }
///
/// List&lt;Order&gt; orders = await db.QueryAsync&lt;Order&gt;($"{Order.Select} WHERE customer = {customer}", ct);
/// var lines = await db.FindChildrenAsync(OrderLine.ForeignKeys.Order, orders, ct);
/// foreach (var order in orders) Show(order, lines.Of(order));
/// </code>
/// </example>
/// <param name="parent">The record whose key the column holds.</param>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SqlForeignKeyAttribute(Type parent) : Attribute {
    /// <summary>The record whose key the column holds.</summary>
    public Type Parent { get; } = parent;

    /// <summary>
    /// The name of the foreign key, which names <c>{Record}.ForeignKeys.{Name}</c>; <see langword="null"/>, the
    /// default, is the parent's type name (<c>Order</c>). Two foreign keys to one record need two names
    /// (<c>From</c>, <c>To</c>); the columns of a composite foreign key share one.
    /// </summary>
    public string? Name { get; init; }
}
