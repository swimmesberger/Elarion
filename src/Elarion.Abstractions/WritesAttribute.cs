namespace Elarion.Abstractions;

/// <summary>
/// Names the resources a command handler writes, so a client knows which queries a successful call makes stale
/// (ADR-0124).
/// </summary>
/// <remarks>
/// Without this attribute a command writes the prefix of its operation name up to the last dot
/// (<c>invoices.finalise</c> writes <c>invoices</c>). <see cref="WritesAttribute"/> adds resources;
/// <see cref="IncludeNameResource"/> = <see langword="false"/> replaces the default. The build warns
/// (<c>ELRES001</c>) on a declared resource that no query of the application reads, which is usually a typo.
/// </remarks>
/// <example>
/// <code>
/// [Operation("invoices.finalise"), Writes("billing.accounts", "notifications")]
/// public sealed class FinaliseInvoice(…) : IHandler&lt;FinaliseInvoice.Command, Result&lt;Unit&gt;&gt; { … }
/// </code>
/// </example>
/// <param name="resources">The resources the command writes, in addition to its name's.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class WritesAttribute(params string[] resources) : Attribute {
    /// <summary>The resources the command writes, in addition to its name's (unless <see cref="IncludeNameResource"/> is off).</summary>
    public string[] Resources { get; } = resources;

    /// <summary>
    /// Whether the resource of the operation name (its prefix up to the last dot) is written too; <see langword="true"/>
    /// by default.
    /// </summary>
    public bool IncludeNameResource { get; init; } = true;
}
