using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.Internal;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Elarion.DataProtection.PostgreSql;

/// <summary>
/// Puts the key ring in the database after every other configuration of it, and keeps the place the host configured before as
/// the source its entries are taken over from (ADR-0261, decision 7).
/// </summary>
/// <remarks>
/// It never fails: a repository without a usable master key refuses each read and write, so nothing falls back to a key ring
/// on the machine, and the start check says why.
/// </remarks>
internal sealed class KeyManagementSetup(IServiceProvider provider) : IPostConfigureOptions<KeyManagementOptions> {
    // Data Protection's own setting: it reads keys from that directory and makes none.
    private const string ReadOnlyDirectory = "ReadOnlyDataProtectionKeyDirectory";

    public void PostConfigure(string? name, KeyManagementOptions options) {
        ArgumentNullException.ThrowIfNull(options);
        if (name != Options.DefaultName || KeyRingConfiguration.StaysOnTheMachine(provider)) return;

        var source = options.XmlRepository;
        if (KeyRingConfiguration.StaysWhereTheHostPutIt(provider.GetRequiredService<IOptions<KeyRingOptions>>().Value, source)) return;

        // The setting turned the making of keys off for a directory that can hold none; the database can.
        if (source is FileSystemXmlRepository && source.GetType() != typeof(FileSystemXmlRepository)
                                              && !string.IsNullOrEmpty(provider.GetService<IConfiguration>()?[ReadOnlyDirectory]))
            options.AutoGenerateKeys = true;

        options.XmlRepository = new SqlKeyRingRepository(
            provider.GetRequiredService<SqlKeyRingStore>(),
            provider.GetRequiredService<IOptions<KeyRingOptions>>(),
            provider.GetRequiredService<IOptions<DataProtectionOptions>>(),
            source,
            provider.GetRequiredService<IActivator>(),
            KeyRingApplicationName.ContentRoot(provider.GetService<IHostEnvironment>()),
            provider.GetService<TimeProvider>() ?? TimeProvider.System,
            provider.GetService<ILogger<SqlKeyRingRepository>>() ?? NullLogger<SqlKeyRingRepository>.Instance);
        options.XmlEncryptor = new HandledByTheStoreEncryptor();
    }
}
