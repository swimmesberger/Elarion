using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Protection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.DataProtection.DataProtectionPackageDefaults")]

namespace Elarion.DataProtection;

/// <summary>
/// The default registration of <c>Elarion.DataProtection</c> (ADR-0152, spec 0056): the Data Protection column protector,
/// registered when a composed module uses protected columns, and the start check that refuses a host outside
/// Development whose key ring is not persisted, or is persisted off the file system without being encrypted at rest
/// (ADR-0227).
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class DataProtectionPackageDefaults : IElarionPackageDefaults {
    /// <summary>The sentence the host refuses to start with when the key ring is not persisted.</summary>
    internal const string UnpersistedKeyRing =
        "Protected columns need a persisted Data Protection key ring outside Development: call PersistKeysToDbContext, "
        + "PersistKeysToFileSystem or another PersistKeysTo… on AddDataProtection(); Data Protection's fallback keeps the "
        + "keys on this machine, or in memory in a container, and every protected column is lost with them.";

    /// <summary>The sentence the host refuses to start with when the key ring rests in a store in the clear.</summary>
    internal const string UnencryptedKeyRing =
        "Protected columns need a Data Protection key ring that is encrypted at rest outside Development, unless it is "
        + "kept on the file system: call ProtectKeysWithCertificate or another ProtectKeysWith… on AddDataProtection(); "
        + "a key ring persisted to a database or another store rests there in the clear, and whoever reads that store "
        + "reads every protected column.";

    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Uses(ElarionCapability.ProtectedColumns))
            elarion.Services.AddElarionColumnProtection();

        // Also for a protector the host registered itself with AddElarionColumnProtection: the check reads what was built.
        elarion.CheckAtStart(static provider => KeyRingGap(provider));
    }

    /// <summary>
    /// The sentence a host whose column protector is this package's refuses to start with, outside Development: its key
    /// ring has no configured repository, or one that is not the file system and no encryptor; otherwise
    /// <see langword="null"/>.
    /// </summary>
    internal static string? KeyRingGap(IServiceProvider provider) {
        if (provider.GetService<IColumnProtector>() is not DataProtectionColumnProtector)
            return null;

        if (provider.GetService<IHostEnvironment>() is { } environment && environment.IsDevelopment())
            return null;

        // Every PersistKeysTo… sets the repository; without one Data Protection picks its fallback when it first runs.
        var keys = provider.GetService<IOptions<KeyManagementOptions>>()?.Value;
        if (keys?.XmlRepository is null)
            return UnpersistedKeyRing;

        // With a repository set, Data Protection encrypts keys only when an encryptor is set too. Keys on the file
        // system rest apart from the database, behind the host's file permissions. Any other repository may be the
        // database the protected columns are in, and nothing here can tell, so it needs an encryptor (ADR-0227).
        // NullXmlEncryptor is Data Protection's own way of writing keys in the clear.
        if (keys.XmlRepository is FileSystemXmlRepository)
            return null;

        return keys.XmlEncryptor is null or NullXmlEncryptor ? UnencryptedKeyRing : null;
    }
}
