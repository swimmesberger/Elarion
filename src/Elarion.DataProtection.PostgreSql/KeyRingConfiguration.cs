using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Elarion.DataProtection.PostgreSql;

/// <summary>What the start checks before it touches the database.</summary>
internal static class KeyRingConfiguration {
    /// <summary>The sentence a host on SQLite refuses to start with, outside Development (FR-032).</summary>
    public const string RefusesSqlite =
        "Elarion.DataProtection.PostgreSql keeps the key ring in PostgreSQL, and this host runs on SQLite: remove the package and "
        + "keep the key ring in files beside the database, AddDataProtection().PersistKeysToFileSystem(…), backed up with it, or "
        + "run the host on PostgreSQL.";

    /// <summary>Whether the package leaves Data Protection as it is: in Development without a master key (FR-017).</summary>
    public static bool StaysOnTheMachine(KeyRingOptions options, IHostEnvironment? environment) {
        return environment?.IsDevelopment() == true && MasterKeys.AreMissing(options);
    }

    /// <summary>As the other overload, for a built host.</summary>
    public static bool StaysOnTheMachine(IServiceProvider provider) {
        return StaysOnTheMachine(provider.GetRequiredService<IOptions<KeyRingOptions>>().Value, provider.GetService<IHostEnvironment>());
    }

    /// <summary>The sentence the host refuses to start with, or <see langword="null"/>. Touches no infrastructure.</summary>
    public static string? Gap(IServiceProvider provider) {
        if (StaysOnTheMachine(provider)) return null;

        try {
            MasterKeys.Read(provider.GetRequiredService<IOptions<KeyRingOptions>>().Value);
        }
        catch (KeyRingException ex) {
            return ex.Message;
        }

        // Together or not at all: the encryptor alone leaves keys in the clear and satisfies the check of ADR-0227.
        var management = provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value;
        return management is { XmlRepository: SqlKeyRingRepository, XmlEncryptor: HandledByTheStoreEncryptor }
            ? null
            : "Something in this host replaced the repository or the encryptor of the key ring after Elarion.DataProtection.PostgreSql "
              + "set both, probably a PostConfigure<KeyManagementOptions>. Remove it, or remove the package. A key ring configured "
              + "with PersistKeysTo… and ProtectKeysWith… needs no removal: it is taken over.";
    }
}
