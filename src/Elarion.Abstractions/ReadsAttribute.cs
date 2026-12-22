namespace Elarion.Abstractions;

/// <summary>
/// Names the resources a query handler reads, so a client knows which commands make its answer stale (ADR-0124).
/// </summary>
/// <remarks>
/// <para>
/// Every operation has resources without this attribute: the prefix of its operation name up to the last dot
/// (<c>invoices.list</c> reads <c>invoices</c>; <c>invoices.catalog.list</c> reads <c>invoices.catalog</c>; a name
/// without a dot has none). <see cref="ReadsAttribute"/> adds resources to that default;
/// <see cref="IncludeNameResource"/> = <see langword="false"/> replaces it.
/// </para>
/// <para>
/// The schema exports the resources of a handler that declares them; the generated client unions the names into
/// <c>RpcResource</c> and invalidates, after a command succeeded, every query that reads a resource the command writes
/// (<see cref="WritesAttribute"/>). A resource is a plain lower-case string; use the resource names of
/// <c>[RequirePermission]</c> where they exist, so authorization and invalidation share one vocabulary.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Operation("notifications.shell"), Reads("invoices.approvals")]   // reads notifications and invoices.approvals
/// public sealed class GetShell(…) : IHandler&lt;GetShell.Query, Result&lt;Shell&gt;&gt; { … }
/// </code>
/// </example>
/// <param name="resources">The resources the query reads, in addition to its name's.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class ReadsAttribute(params string[] resources) : Attribute {
    /// <summary>The resources the query reads, in addition to its name's (unless <see cref="IncludeNameResource"/> is off).</summary>
    public string[] Resources { get; } = resources;

    /// <summary>
    /// Whether the resource of the operation name (its prefix up to the last dot) is read too; <see langword="true"/> by
    /// default. Set <see langword="false"/> when the name's prefix is not what the query reads.
    /// </summary>
    public bool IncludeNameResource { get; init; } = true;
}
