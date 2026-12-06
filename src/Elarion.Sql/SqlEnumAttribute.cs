namespace Elarion.Sql;

/// <summary>
/// Stores an enum other than the assembly's <see cref="UseElarionSqlAttribute.EnumStorage"/> says (spec 0017). On an
/// enum type it sets how that type is stored everywhere: in generated statements and in hand-written ones. On an enum
/// property of a <see cref="SqlRecordAttribute">[SqlRecord]</see> type it sets that one column, for the record's
/// generated mapper and statements only; an enum value in a hand-written statement binds by its type's rule.
/// </summary>
/// <example>
/// <code>
/// [SqlEnum(SqlEnumStorage.Number)] public enum Priority { Low = 1, High = 2 }   // stored as its number
///
/// [SqlEnum(SqlEnumStorage.Number)] public Status LegacyStatus { get; init; }   // one legacy integer column
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Enum | AttributeTargets.Property)]
public sealed class SqlEnumAttribute(SqlEnumStorage storage) : Attribute {
    /// <summary>How the enum, or the property's column, is stored.</summary>
    public SqlEnumStorage Storage { get; } = storage;
}
