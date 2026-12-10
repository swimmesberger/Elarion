using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Modules;

/// <summary>
/// The registration of a module's service under a module contract (ADR-0172): a factory that hands out the generated
/// contract forwarder while the host tracks module code, and the implementation itself otherwise. It keeps the
/// implementation's type, which a factory registration does not show, so the composition document and the start check
/// name the implementation rather than a factory.
/// </summary>
public sealed class ModuleContractServiceDescriptor : ServiceDescriptor {
    /// <summary>Registers <paramref name="contract"/> through <paramref name="factory"/>, implemented by <paramref name="implementation"/>.</summary>
    /// <param name="contract">The module contract.</param>
    /// <param name="implementation">The module's service that implements it.</param>
    /// <param name="factory">The factory: the forwarder or the implementation.</param>
    /// <param name="lifetime">The service's lifetime.</param>
    public ModuleContractServiceDescriptor(Type contract, Type implementation, Func<IServiceProvider, object> factory,
        ServiceLifetime lifetime) : base(contract, factory, lifetime) {
        ArgumentNullException.ThrowIfNull(implementation);
        Implementation = implementation;
    }

    /// <summary>The module's service that implements the contract.</summary>
    public Type Implementation { get; }
}
