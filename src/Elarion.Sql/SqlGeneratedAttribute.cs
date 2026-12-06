namespace Elarion.Sql;

/// <summary>
/// Marks a property of a <see cref="SqlRecordAttribute">[SqlRecord]</see> type whose value the database assigns:
/// an identity or serial key, a column default, a generated column, or the PostgreSQL system column <c>xmin</c>
/// (ADR-0137). Insert, upsert and update never send a value for it, and <c>InsertAsync</c> and <c>UpdateAsync</c>
/// read it back with <c>RETURNING</c>, so the row they return carries what the database stored.
/// </summary>
/// <remarks>
/// A generated column is still read by every query and has no assignment in <c>Order.Set</c>. A
/// <see cref="SqlVersionAttribute">[SqlVersion]</see> that is also generated is compared and read back, never
/// written.
/// </remarks>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SqlGeneratedAttribute : Attribute;
