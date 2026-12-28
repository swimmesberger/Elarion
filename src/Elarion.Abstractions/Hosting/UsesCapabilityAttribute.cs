namespace Elarion.Abstractions.Hosting;

/// <summary>
/// Names the capability a contract belongs to (ADR-0306): a type of a composed module, a kernel service or a class of the
/// host that takes the marked type in a constructor uses the capability, so the composition entry registers the
/// default of the package that provides it. A parameter of type <c>IEnumerable&lt;T&gt;</c> counts as one of <c>T</c>; a
/// parameter that may be missing (nullable, or with a default value) is an optional use, which refuses no host.
/// </summary>
/// <remarks>
/// It goes on every interface or class of a battery that application code can inject. The generator reads it from the
/// parameter's type when the application is built; nothing reads it at run time.
/// </remarks>
/// <param name="capability">The capability whose provider registers the marked type.</param>
[AttributeUsage(AttributeTargets.Interface | AttributeTargets.Class, Inherited = false)]
public sealed class UsesCapabilityAttribute(ElarionCapability capability) : Attribute {
    /// <summary>The capability whose provider registers the marked type.</summary>
    public ElarionCapability Capability { get; } = capability;
}
