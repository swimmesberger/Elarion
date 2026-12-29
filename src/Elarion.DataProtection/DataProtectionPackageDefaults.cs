using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Mail;
using Elarion.Abstractions.Protection;
using Elarion.DataProtection.KeyRing;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.DataProtection.DataProtectionPackageDefaults")]

namespace Elarion.DataProtection;

/// <summary>
/// The default registration of <c>Elarion.DataProtection</c> (ADR-0152, spec 0056): the Data Protection column protector,
/// registered when something uses protected columns, sends mails, whose confidential ones are such columns (spec 0158), or
/// sends webhooks, whose secrets are (spec 0159), and the start check that refuses a host outside
/// Development whose key ring is not persisted, or is persisted off the file system without being encrypted at rest
/// (ADR-0227).
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class DataProtectionPackageDefaults : IElarionPackageDefaults {
    /// <summary>The sentence the host refuses to start with when the key ring is not persisted.</summary>
    internal const string UnpersistedKeyRing =
        "Protected columns need a persisted Data Protection key ring outside Development: "
        + "run the host on PostgreSQL (UsePostgreSql), where Elarion.DataProtection keeps the key ring in the database, or call "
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
        // A protector the host registers itself with AddElarionColumnProtection, before or after, is checked whoever uses it.
        var isDefault = (elarion.Uses(ElarionCapability.ProtectedColumns) || elarion.Uses(ElarionCapability.Mail)
                                                                          || elarion.Uses(ElarionCapability.Webhooks))
                        && elarion.Services.All(static descriptor => descriptor.IsKeyedService || descriptor.ServiceType != typeof(IColumnProtector));
        if (isDefault) elarion.Services.AddElarionColumnProtection();

        elarion.CheckAtStart(provider => !isDefault || Protects(provider) ? KeyRingGap(provider) : null);
    }

    // A module that is switched off here protects nothing on this node. A use that may go without a protector counts: there is one
    // now, and what it encrypts is lost with the keys.
    private static bool Protects(IServiceProvider provider) {
        return provider.GetServices<ElarionCapabilityUse>().Any(use => !use.IsModuleSwitchedOff && use.Capability switch {
            ElarionCapability.ProtectedColumns or ElarionCapability.Webhooks => true,
            // ASP.NET Core Identity would send its mails in every host that has it, also in one without a mailer.
            ElarionCapability.Mail => provider.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IMailer)),
            _ => false
        });
    }

    /// <summary>
    /// The sentence a host whose column protector is this package's refuses to start with, outside Development: its key
    /// ring has no configured repository, or one that is not the file system and no encryptor; otherwise
    /// <see langword="null"/>.
    /// </summary>
    internal static string? KeyRingGap(IServiceProvider provider) {
        if (provider.GetService<IColumnProtector>() is not DataProtectionColumnProtector)
            return null;

        return KeyRingRest.Check(provider) switch {
            KeyRingFinding.NotPersisted => UnpersistedKeyRing,
            KeyRingFinding.InTheClear => UnencryptedKeyRing,
            _ => null
        };
    }
}
