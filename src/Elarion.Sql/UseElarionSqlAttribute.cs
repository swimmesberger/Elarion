namespace Elarion.Sql;

/// <summary>The database provider the SQL mapper generator emits provider-specific code for.</summary>
public enum SqlProvider {
    /// <summary>Provider-neutral emission (plain ADO.NET, values inferred by the provider).</summary>
    Portable = 0,

    /// <summary>
    /// PostgreSQL via Npgsql: <see cref="SqlJsonAttribute">[SqlJson]</see> parameters bind as
    /// <c>NpgsqlDbType.Jsonb</c> (a plain string parameter would fail PostgreSQL's jsonb type check), and the
    /// column types only PostgreSQL has are mapped: arrays, ranges, network addresses, and a
    /// <see cref="SqlColumnAttribute.TypeName"/>. The consuming assembly must reference Npgsql. A statement of such
    /// an assembly that runs on another provider skips the PostgreSQL parameter types.
    /// </summary>
    Npgsql = 1
}

/// <summary>How an enum column is stored (spec 0017).</summary>
public enum SqlEnumStorage {
    /// <summary>
    /// The member's declared name, as text. The default: a text column survives reordering and inserting enum
    /// members, and reads as itself in a database a person migrates and debugs. A <c>[Flags]</c> enum, whose
    /// combinations have no single name, is stored as its number.
    /// </summary>
    Text = 0,

    /// <summary>The enum's underlying integer value.</summary>
    Number = 1
}

/// <summary>
/// The assembly's rules for the SQL mapper generator: the provider it emits for (precedent: the keyset emitter under
/// <c>[UseElarionEntityFrameworkCore(Provider = …)]</c>) and how its enums are stored. Without it, emission stays
/// provider-neutral and enums are stored as text.
/// </summary>
/// <example>
/// <code>
/// [assembly: Elarion.Sql.UseElarionSql(Provider = Elarion.Sql.SqlProvider.Npgsql)]
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class UseElarionSqlAttribute : Attribute {
    /// <summary>The provider to emit for; defaults to <see cref="SqlProvider.Portable"/>.</summary>
    public SqlProvider Provider { get; init; }

    /// <summary>
    /// How the enums of this assembly's records, and an enum in an interpolated statement, are stored; defaults to
    /// <see cref="SqlEnumStorage.Text"/>. An enum type or a property overrides it with
    /// <see cref="SqlEnumAttribute">[SqlEnum]</see>.
    /// </summary>
    public SqlEnumStorage EnumStorage { get; init; }
}
