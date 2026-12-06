namespace Elarion.Sql;

/// <summary>
/// Flattens a value object into several columns of the record's table (spec 0017): <c>Money Price</c> with
/// <c>Amount</c> and <c>Currency</c> maps to the columns <c>price_amount</c> and <c>price_currency</c>. The value
/// object's own properties follow the same rules as a record's (<see cref="SqlColumnAttribute">[SqlColumn]</see>,
/// <see cref="SqlIgnoreAttribute">[SqlIgnore]</see>, converters, enums); it is constructed through its constructor
/// or an object initializer, like a record.
/// </summary>
/// <remarks>
/// A nullable value object is stored as all of its columns <c>NULL</c>, and read as <see langword="null"/> when all of
/// them are. A flattened property cannot be the key or the version, and its record's <c>Set</c> assigns all of its
/// columns at once. One level only: a value object cannot flatten another.
/// </remarks>
/// <example>
/// <code>
/// public readonly record struct Money(decimal Amount, string Currency);
///
/// [SqlEmbedded] public required Money Price { get; init; }                     // price_amount, price_currency
/// [SqlEmbedded(Prefix = "")] public required Money Total { get; init; }        // amount, currency
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SqlEmbeddedAttribute : Attribute {
    /// <summary>
    /// The text put in front of each column name of the value object. <see langword="null"/>, the default, is the
    /// property's column name (its snake_case, or its <see cref="SqlColumnAttribute">[SqlColumn]</see>) and an
    /// underscore; an empty prefix maps the value object's columns by their own names.
    /// </summary>
    public string? Prefix { get; init; }
}
