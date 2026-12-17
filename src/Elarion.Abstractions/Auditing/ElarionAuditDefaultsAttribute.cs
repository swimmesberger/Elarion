namespace Elarion.Abstractions.Auditing;

/// <summary>
/// Opts an assembly or module into audit-by-default: every <b>command</b> handler in scope is audited as if
/// it carried <see cref="AuditableAttribute"/>, unless it opts out with <c>[Auditable(Enabled = false)]</c>.
/// Declared on the assembly or on an <c>[AppModule]</c> class.
/// </summary>
/// <remarks>
/// Read access is audited by defaults only when <see cref="Reads"/> says so; without it read auditing is per handler
/// (<c>[Auditable]</c> on the query). An event consumer is never audited by defaults: it runs on a delivery scope
/// with no caller. The source generator reads this at compile time and attaches the audit decorators to every
/// in-scope handler the defaults cover.
/// </remarks>
/// <example>
/// <code>
/// // Every command, and every read, of this assembly is audited; a handler opts out with [Auditable(Enabled = false)].
/// [assembly: ElarionAuditDefaults(Reads = true)]
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class ElarionAuditDefaultsAttribute : Attribute {
    /// <summary>
    /// Whether the defaults also cover read access (ADR-0228): every handler in scope that is not a command, that is
    /// a query (<c>IQuery</c>) and a handler whose request is neither a command nor a query. The default is
    /// <see langword="false"/>. Declared on the assembly and on a module, reads are audited where either says so.
    /// </summary>
    /// <remarks>
    /// A read is recorded once it succeeded, in a statement of its own, and a denied or failed one like any other. The
    /// record names the operation and its resource type; the handler names the record that was read with
    /// <c>IAuditScope.SetResourceId</c>. Opt a read that needs no record out with <c>[Auditable(Enabled = false)]</c>:
    /// each audited read costs one insert.
    /// </remarks>
    public bool Reads { get; init; }
}
