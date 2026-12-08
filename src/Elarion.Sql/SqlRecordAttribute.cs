namespace Elarion.Sql;

/// <summary>
/// Marks a row type for SQL mapper generation: the bundled generator emits a sealed
/// <c>{Type}SqlMapper : ISqlRowMapper&lt;T&gt;</c> with ordinal-cached typed reads, typed parameter
/// binding, and <c>TableName</c>/column-name constants. There is no reflection twin — a type without
/// <c>[SqlRecord]</c> has no mapper to call, so an unmapped type is a compile error, never a silent
/// runtime fallback (ADR-0058).
/// </summary>
/// <remarks>
/// Column names default to the snake_case of the property name (matching the EF convention); override
/// per property with <see cref="SqlColumnAttribute"/>. The table name defaults to the snake_case of the
/// type name — no pluralization is guessed; pass <paramref name="tableName"/> when the table is named
/// differently.
/// </remarks>
/// <example>
/// <code>
/// [SqlRecord("orders")]
/// public sealed record Order {
///     public required Guid Id { get; init; }
///     public required string CustomerName { get; init; }
///     public string? Note { get; init; }
/// }
///
/// var orders = await connection.QueryAsync(
///     OrderSqlMapper.Instance,
///     $"SELECT {OrderSqlMapper.Columns.All:raw} FROM {OrderSqlMapper.TableName:raw} WHERE id = {id}");
/// </code>
/// </example>
/// <remarks>
/// With a schema snapshot (<c>elarion-sql-schema.json</c>, written by <c>db snapshot</c>) in the project, the generator
/// checks every record against its table: a missing column, a type or nullability that does not match, a key that is
/// neither the primary key nor a unique key, and an enum stored as text whose names the column does not allow are build
/// errors (ADR-0150).
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
public sealed class SqlRecordAttribute(string? tableName = null) : Attribute {
    /// <summary>The table name; <see langword="null"/> derives the snake_case of the type name.</summary>
    public string? TableName { get; } = tableName;

    /// <summary>
    /// Whether the generator writes a property for every column of the table that the record does not declare itself,
    /// from the schema snapshot: a record from the schema (ADR-0150). The table's primary key becomes the key, its
    /// identity and computed columns are generated, and a column named <c>version</c> of type <c>int</c> or
    /// <c>bigint</c> is the version, unless the record declares its own. A column's comment becomes the property's
    /// documentation. A property the record declares keeps its name, type and attributes and is checked against its
    /// column instead.
    /// </summary>
    /// <example>
    /// <code>
    /// [SqlRecord("devices", FromSchema = true)]
    /// public sealed partial record Device;
    /// </code>
    /// </example>
    public bool FromSchema { get; init; }

    /// <summary>
    /// The static member of the record that builds the statement the record is a row of: a row record from a statement
    /// (ADR-0176). The member is a property, a parameterless or parameterized method, or a field that returns
    /// <c>new SqlStatement($"…")</c> of one fixed-text interpolated string. The generator registers that text for
    /// <c>db snapshot</c> to describe, and writes a property for every result column of the description that the record
    /// does not declare itself: named from the column, of the type the column holds, nullable unless the description
    /// says the column cannot be NULL. A column of the nullable side of an outer join is nullable. A property the record
    /// declares keeps its name, type and attributes and is checked against its result column instead. The record maps
    /// no table: it is read, not written.
    /// </summary>
    /// <example>
    /// <code>
    /// [SqlRecord(FromStatement = nameof(Query))]
    /// public sealed partial record InvoiceLine {
    ///     public static SqlStatement Query(Guid customer) => new(
    ///         $"SELECT i.id, i.total, p.name FROM invoices i LEFT JOIN people p ON p.id = i.payer WHERE i.customer = {customer}");
    /// }
    ///
    /// var lines = await session.QueryAsync&lt;InvoiceLine&gt;(InvoiceLine.Query(customer), ct);
    /// </code>
    /// </example>
    public string? FromStatement { get; init; }

    /// <summary>
    /// Columns a record from the schema leaves out: a column still in the table and no longer read, for the phase of a
    /// rolling deployment before a script drops it. It must be nullable or have a default, or inserts fail.
    /// </summary>
    public string[]? Omit { get; init; }
}
