namespace Elarion.Sql;

/// <summary>
/// Overrides the column name of a property on a <see cref="SqlRecordAttribute">[SqlRecord]</see> type (the default is
/// the snake_case of the property name), and may name the database type its parameters are sent as.
/// </summary>
/// <example>
/// <code>
/// [SqlColumn("email", TypeName = "citext")] public required string Email { get; init; }
/// [SqlColumn(TypeName = "citext")] public required string Login { get; init; }   // column "login"
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SqlColumnAttribute : Attribute {
    /// <summary>Keeps the default column name; set <see cref="TypeName"/>.</summary>
    public SqlColumnAttribute() {
    }

    /// <summary>Maps the property to the column <paramref name="name"/>.</summary>
    /// <param name="name">The column name as it appears in SQL.</param>
    public SqlColumnAttribute(string name) {
        Name = name;
    }

    /// <summary>The column name as it appears in SQL, or <see langword="null"/> for the default.</summary>
    public string? Name { get; }

    /// <summary>
    /// The database type the column's parameters are sent as, when the value's own type would pick another one:
    /// <c>citext</c> for a <see cref="string"/>, so that a comparison with the column ignores case, or the name of a
    /// PostgreSQL enum type for an enum stored as text (spec 0017). PostgreSQL only: it needs
    /// <c>[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]</c> (<c>ELSQL017</c> otherwise), and a statement
    /// run on another provider sends the value with its own type.
    /// </summary>
    public string? TypeName { get; init; }
}
