using Elarion.Abstractions.Authorization;

namespace Elarion.Sql;

/// <summary>
/// The two predicates that name no column: no row, and every row. What a method of a
/// <see cref="ResourceFilterAttribute{TEntity}">[ResourceFilter]</see> answers when it grants nothing to a caller,
/// or everything (ADR-0287).
/// </summary>
/// <remarks>
/// They are predicates like any other, <c>FALSE</c> and <c>TRUE</c>, so a statement splices them without a special case:
/// there is no <see langword="null"/> that means "unrestricted" and could be read as "nothing to add".
/// </remarks>
public static class SqlRows {
    /// <summary>No row (<c>FALSE</c>).</summary>
    public static SqlStatement None { get; } = SqlStatement.Verbatim("FALSE");

    /// <summary>Every row (<c>TRUE</c>).</summary>
    public static SqlStatement All { get; } = SqlStatement.Verbatim("TRUE");
}
