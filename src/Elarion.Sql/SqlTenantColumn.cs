using System.ComponentModel;
using System.Globalization;
using Elarion.Abstractions.MultiTenancy;

namespace Elarion.Sql;

/// <summary>The type of a tenant column (ADR-0190).</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public enum SqlTenantKind {
    /// <summary>A <see cref="System.Guid"/> column (<c>uuid</c>).</summary>
    Guid,

    /// <summary>A <see cref="string"/> column (<c>text</c>).</summary>
    String,

    /// <summary>An <see cref="int"/> column (<c>integer</c>).</summary>
    Int32,

    /// <summary>A <see cref="long"/> column (<c>bigint</c>).</summary>
    Int64
}

/// <summary>
/// The tenant column of a <see cref="SqlTenantScopedAttribute">[SqlTenantScoped]</see> record (ADR-0190), reached
/// through <see cref="ISqlRecord{TSelf}.Tenant"/>: its name, its type, the predicate the generated statements by key
/// carry, and the conversions the runtime binds, stamps and compares the tenant with.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlTenantColumn {
    /// <summary>Describes the tenant column <paramref name="column"/> of type <paramref name="kind"/>.</summary>
    /// <param name="column">The column as SQL text names it: <c>tenant_id</c>, or <c>"TenantId"</c> quoted (ADR-0185).</param>
    /// <param name="kind">The column's type.</param>
    public SqlTenantColumn(string column, SqlTenantKind kind) {
        ArgumentException.ThrowIfNullOrEmpty(column);
        Column = column;
        Parameter = SqlParameterNames.Of(column);
        Kind = kind;
        Predicate = PredicateOf(column);
    }

    /// <summary>The column as SQL text names it: bare, or in double quotes when its spelling needs them.</summary>
    public string Column { get; }

    /// <summary>The name of the parameter a row's tenant binds to in the generated writes.</summary>
    public string Parameter { get; }

    /// <summary>The column's type.</summary>
    public SqlTenantKind Kind { get; }

    /// <summary>
    /// The fragment the generated statements by key end their predicate with, <c> AND tenant_id = @elarion_tenant</c>;
    /// the system scope takes it out.
    /// </summary>
    public string Predicate { get; }

    /// <summary>The parameter the tenant predicate binds the current tenant to.</summary>
    public const string ParameterName = "elarion_tenant";

    /// <summary>The fragment a tenant column adds to a predicate: <c> AND tenant_id = @elarion_tenant</c>.</summary>
    /// <param name="column">The tenant column.</param>
    public static string PredicateOf(string column) {
        return " AND " + column + " = @" + ParameterName;
    }

    /// <summary>
    /// The value <paramref name="tenantId"/> binds as for this column; throws <see cref="TenantScopeViolationException"/>
    /// when it does not convert.
    /// </summary>
    /// <param name="tenantId">The current tenant.</param>
    public object Parse(string tenantId) {
        ArgumentNullException.ThrowIfNull(tenantId);
        switch (Kind) {
            case SqlTenantKind.String:
                return tenantId;
            case SqlTenantKind.Guid when System.Guid.TryParse(tenantId, out var guid):
                return guid;
            case SqlTenantKind.Int32
                when int.TryParse(tenantId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var int32):
                return int32;
            case SqlTenantKind.Int64
                when long.TryParse(tenantId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var int64):
                return int64;
            default:
                throw new TenantScopeViolationException(
                    $"The current tenant '{tenantId}' is not a {Kind} value, the type of the tenant column '{Column}'.");
        }
    }

    /// <summary>
    /// Whether <paramref name="value"/> is an unset tenant: <see langword="null"/>, empty, <see cref="System.Guid.Empty"/>
    /// or <c>0</c>.
    /// </summary>
    /// <param name="value">A tenant value as a row holds it.</param>
    public static bool IsUnset(object? value) {
        return value switch {
            null or DBNull => true,
            string text => text.Length == 0,
            System.Guid guid => guid == System.Guid.Empty,
            int int32 => int32 == 0,
            long int64 => int64 == 0,
            _ => false
        };
    }
}
