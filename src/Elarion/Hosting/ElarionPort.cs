namespace Elarion.Hosting;

/// <summary>
/// A port of a composed module (ADR-0153): a required port (<c>[RequiredPort]</c>, exactly one implementation) or an
/// extension point (<c>[ExtensionPoint]</c>, any number of contributions). The composition registers one per port of
/// every module that is switched on, so a test or a tool can list them with <c>GetServices&lt;ElarionPort&gt;()</c>.
/// </summary>
public sealed record ElarionPort {
    /// <summary>The module that declares the port.</summary>
    public required string Module { get; init; }

    /// <summary>The port's interface.</summary>
    public required Type Type { get; init; }

    /// <summary>Whether it is a required port; otherwise it is an extension point.</summary>
    public required bool IsRequired { get; init; }
}
