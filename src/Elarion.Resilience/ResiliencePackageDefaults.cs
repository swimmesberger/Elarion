using System.Reflection;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Resilience.ResiliencePackageDefaults")]

namespace Elarion.Resilience;

/// <summary>
/// The default registration of <c>Elarion.Resilience</c> (ADR-0152): the Microsoft.Extensions.Resilience runtime,
/// registered when a composed module has a <c>[Resilient]</c> handler.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class ResiliencePackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Uses(ElarionCapability.Resilience))
            elarion.Services.AddElarionResilience();
    }
}
