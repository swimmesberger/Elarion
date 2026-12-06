namespace Elarion.Sql;

/// <summary>
/// Marks the key of a <see cref="SqlRecordAttribute">[SqlRecord]</see> type (ADR-0137). Several marked properties
/// form one composite key, in the order they are declared. A record with a key gains the key statements: a key
/// factory (<c>Order.ByKey(id)</c>), <c>FindAsync</c>, <c>DeleteAsync</c>, the partial update through
/// <c>Order.Set</c>, and, depending on whether it has a <see cref="SqlVersionAttribute">[SqlVersion]</see>, the
/// checked <c>UpdateAsync(row)</c> or <c>OverwriteAsync(row)</c> and <c>UpsertAsync(row)</c>.
/// </summary>
/// <remarks>
/// A key property must be mapped, not nullable and not <see cref="SqlJsonAttribute">[SqlJson]</see>; otherwise the
/// build reports <c>ELSQL013</c>. The only predicate the generator ever writes is this key, with the record's
/// version when it has one; every other statement stays hand-written SQL.
/// </remarks>
/// <example>
/// <code>
/// [SqlRecord("orders")]
/// public sealed partial record Order {
///     [SqlKey] public required Guid Id { get; init; }
///     public required OrderStatus Status { get; init; }
///     [SqlVersion] public int Version { get; init; }
/// }
///
/// var order = await sql.FindAsync(Order.ByKey(id), ct);
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SqlKeyAttribute : Attribute;
