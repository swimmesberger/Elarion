using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Protection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.DataProtection.DataProtectionPackageDefaults")]

namespace Elarion.DataProtection;

/// <summary>
/// The default registration of <c>Elarion.DataProtection</c> (ADR-0152, spec 0056): the Data Protection column protector,
/// registered when a composed module uses protected columns, and the start check that refuses a host whose key ring is
/// not persisted outside Development.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class DataProtectionPackageDefaults : IElarionPackageDefaults {
    /// <summary>The sentence the host refuses to start with when the key ring is not persisted.</summary>
    internal const string UnpersistedKeyRing =
        "Protected columns need a persisted Data Protection key ring outside Development: call PersistKeysToDbContext, "
        + "PersistKeysToFileSystem or another PersistKeysTo… on AddDataProtection(); Data Protection's fallback keeps the "
        + "keys on this machine, or in memory in a container, and every protected column is lost with them.";

    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Uses(ElarionCapability.ProtectedColumns))
            elarion.Services.AddElarionColumnProtection();

        // Also for a protector the host registered itself with AddElarionColumnProtection: the check reads what was built.
        elarion.CheckAtStart(static provider => MissingKeyRing(provider));
    }

    /// <summary>
    /// The sentence a host whose column protector is this package's, outside Development, with no configured key
    /// repository refuses to start with; otherwise <see langword="null"/>.
    /// </summary>
    internal static string? MissingKeyRing(IServiceProvider provider) {
        if (provider.GetService<IColumnProtector>() is not DataProtectionColumnProtector)
            return null;

        if (provider.GetService<IHostEnvironment>() is { } environment && environment.IsDevelopment())
            return null;

        // Every PersistKeysTo… sets the repository; without one Data Protection picks its fallback when it first runs.
        var keys = provider.GetService<IOptions<KeyManagementOptions>>()?.Value;
        return keys?.XmlRepository is null ? UnpersistedKeyRing : null;
    }
}
