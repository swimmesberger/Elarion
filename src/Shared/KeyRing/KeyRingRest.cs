using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Elarion.DataProtection.KeyRing;

/// <summary>What is wrong with where a host's Data Protection key ring rests (ADR-0206, ADR-0227).</summary>
internal enum KeyRingFinding {
    /// <summary>Nothing, or the host runs in the Development environment.</summary>
    None,

    /// <summary>No key repository is configured: the keys stay on the machine, or in memory in a container.</summary>
    NotPersisted,

    /// <summary>The key repository is not the file system and no key encryptor is configured.</summary>
    InTheClear
}

/// <summary>
/// Reads where a host's Data Protection key ring rests, for the start checks of what the key ring protects: protected
/// columns and secret settings. Compiled into each package that protects with Data Protection, so neither depends on
/// the other.
/// </summary>
internal static class KeyRingRest {
    /// <summary>The gap of the host <paramref name="provider"/> was built for, outside Development.</summary>
    public static KeyRingFinding Check(IServiceProvider provider) {
        if (provider.GetService<IHostEnvironment>() is { } environment && environment.IsDevelopment())
            return KeyRingFinding.None;

        // Every PersistKeysTo… sets the repository; without one Data Protection picks its fallback when it first runs.
        var keys = provider.GetService<IOptions<KeyManagementOptions>>()?.Value;
        if (keys?.XmlRepository is null)
            return KeyRingFinding.NotPersisted;

        // With a repository set, Data Protection encrypts keys only when an encryptor is set too. Keys on the file
        // system rest apart from the database, behind the host's file permissions. Any other repository may be the
        // database the protected data is in, and nothing here can tell, so it needs an encryptor (ADR-0227).
        // NullXmlEncryptor is Data Protection's own way of writing keys in the clear.
        if (keys.XmlRepository is FileSystemXmlRepository)
            return KeyRingFinding.None;

        return keys.XmlEncryptor is null or NullXmlEncryptor ? KeyRingFinding.InTheClear : KeyRingFinding.None;
    }
}
