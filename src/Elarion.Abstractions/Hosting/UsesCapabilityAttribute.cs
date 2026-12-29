namespace Elarion.Abstractions.Hosting;

/// <summary>
/// Says of an interface that a host needs a capability for it (ADR-0152): each type of a module that injects it through a
/// constructor is an <see cref="ElarionCapabilityUse"/>. The package that provides the capability is then registered, and a host
/// without one does not start and names the type.
/// </summary>
/// <example>
/// <code>
/// [UsesCapability(ElarionCapability.ProtectedColumns)]
/// public interface IColumnProtector { … }
/// </code>
/// </example>
/// <param name="capability">The capability whose provider registers the interface.</param>
[AttributeUsage(AttributeTargets.Interface, Inherited = false)]
public sealed class UsesCapabilityAttribute(ElarionCapability capability) : Attribute {
    /// <summary>The capability whose provider registers the interface.</summary>
    public ElarionCapability Capability { get; } = capability;
}
