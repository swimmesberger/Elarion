namespace Elarion.Sql;

/// <summary>
/// Declares an <see cref="ISqlConverter{TValue, TProvider}"/> (spec 0017). On the assembly it is the rule for every
/// <see cref="SqlRecordAttribute">[SqlRecord]</see> of the assembly and for a value of the type in an interpolated
/// statement; on a property it applies to that property's column only, and wins over the assembly's rule.
/// </summary>
/// <example>
/// <code>
/// [assembly: SqlConverter(typeof(MoneyCodeConverter))]
///
/// [SqlConverter(typeof(LegacyIdConverter))] public required LegacyId Id { get; init; }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Property, AllowMultiple = true)]
public sealed class SqlConverterAttribute(Type converterType) : Attribute {
    /// <summary>A type that implements <see cref="ISqlConverter{TValue, TProvider}"/> once or more.</summary>
    public Type ConverterType { get; } = converterType;
}
