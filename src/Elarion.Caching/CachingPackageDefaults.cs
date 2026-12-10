using System.Reflection;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Caching.CachingPackageDefaults")]

namespace Elarion.Caching;

/// <summary>
/// The default registration of <c>Elarion.Caching</c> (ADR-0152): the HybridCache-backed handler cache, registered when
/// a composed module caches a handler's results.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class CachingPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Uses(ElarionCapability.Caching))
            elarion.Services.AddElarionHandlerCaching();
    }
}
