using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.DataProtection.KeyRing;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Settings.DataProtection.SettingsDataProtectionPackageDefaults")]

namespace Elarion.Settings.DataProtection;

/// <summary>
/// The default registration of <c>Elarion.Settings.DataProtection</c> (ADR-0152): the start check that refuses a host
/// outside Development whose secret settings are protected by a key ring that is not persisted, or is persisted off
/// the file system without being encrypted at rest (ADR-0227, extended to secret settings by ADR-0230). It registers no protector: a host opts into one with
/// <c>AddElarionSettingsDataProtection</c>.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class SettingsDataProtectionPackageDefaults : IElarionPackageDefaults {
    /// <summary>The sentence the host refuses to start with when the key ring is not persisted.</summary>
    internal const string UnpersistedKeyRing =
        "Secret settings need a persisted Data Protection key ring outside Development: "
        + "reference Elarion.DataProtection on a host with PostgreSQL, or call PersistKeysToFileSystem "
        + "or another PersistKeysTo… on AddDataProtection(); Data Protection's fallback keeps the keys on this machine, "
        + "or in memory in a container, and every secret setting is lost with them.";

    /// <summary>The sentence the host refuses to start with when the key ring rests in a store in the clear.</summary>
    internal const string UnencryptedKeyRing =
        "Secret settings need a Data Protection key ring that is encrypted at rest outside Development, unless it is "
        + "kept on the file system: call ProtectKeysWithCertificate or another ProtectKeysWith… on AddDataProtection(); "
        + "a key ring persisted to a database or another store rests there in the clear, and whoever reads that store "
        + "reads every secret setting.";

    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        elarion.CheckAtStart(static provider => KeyRingGap(provider));
    }

    /// <summary>
    /// The sentence a host whose setting protector is this package's refuses to start with, outside Development: its
    /// key ring has no configured repository, or one that is not the file system and no encryptor; otherwise
    /// <see langword="null"/>.
    /// </summary>
    internal static string? KeyRingGap(IServiceProvider provider) {
        if (provider.GetService<ISettingValueProtector>() is not DataProtectionSettingValueProtector)
            return null;

        return KeyRingRest.Check(provider) switch {
            KeyRingFinding.NotPersisted => UnpersistedKeyRing,
            KeyRingFinding.InTheClear => UnencryptedKeyRing,
            _ => null
        };
    }
}
