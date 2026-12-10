namespace Elarion.Sql;

/// <summary>
/// Marks a <see cref="SqlRecordAttribute">[SqlRecord]</see> whose table holds rows per tenant (ADR-0190): every
/// statement the SQL tier writes for the record reads and changes only the rows of the current tenant of
/// <c>ITenantContext</c>, and writes rows into it.
/// </summary>
/// <remarks>
/// <para>
/// The record maps the tenant column, <c>tenant_id</c> unless <see cref="Column"/> names another, as a property of type
/// <see cref="Guid"/>, <see cref="string"/>, <see cref="int"/> or <see cref="long"/> that is not nullable, generated, the
/// version, JSON, an array or flattened (<c>ELSQL066</c>). The column may be part of the key. A row record from a
/// statement (<c>FromStatement</c>) maps no table and cannot be marked (<c>ELSQL066</c>): its statement carries the
/// tenant filter, which <c>ELSQL068</c> checks.
/// </para>
/// <para>
/// A statement by key carries the tenant predicate and binds the current tenant. A statement that sends a row stamps
/// the current tenant into a row whose tenant is unset (<see cref="Guid.Empty"/>, <see langword="null"/> or empty,
/// <c>0</c>) and throws <c>TenantScopeViolationException</c> for a row of another tenant; a whole-row update never
/// changes the tenant. Without a tenant every statement throws <c>TenantScopeViolationException</c>; inside
/// <c>ITenantContext.SystemScope()</c> the statements by key work across tenants and a row must name its tenant.
/// </para>
/// <para>
/// Hand-written SQL is the application's: the build warns on a fixed-text statement over the table that never names the
/// tenant column (<c>ELSQL068</c>), <c>session.TenantId&lt;T&gt;()</c> answers the tenant to bind, and on PostgreSQL
/// <c>EnforceTenantRows()</c> adds row-level security as a second line.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [SqlRecord("projects")]
/// [SqlTenantScoped]
/// public sealed partial record ProjectRow([property: SqlKey] Guid Id, Guid TenantId, string Name);
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class SqlTenantScopedAttribute : Attribute {
    /// <summary>The default tenant column.</summary>
    public const string DefaultColumn = "tenant_id";

    /// <summary>The tenant column of the record's table; <c>tenant_id</c> by default.</summary>
    public string Column { get; init; } = DefaultColumn;
}
