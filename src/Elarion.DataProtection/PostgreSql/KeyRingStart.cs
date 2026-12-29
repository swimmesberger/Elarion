using System.Data.Common;
using Elarion.Hosting;
using Elarion.Migrations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.DataProtection.PostgreSql;

/// <summary>
/// Loads the key ring while the host starts, after its migrations, and stops the start when it cannot be used (ADR-0261,
/// decision 5). Data Protection's own start-up service only logs such a failure.
/// </summary>
internal sealed partial class KeyRingStart(IServiceProvider provider, SqlKeyRingStore store, ILogger<KeyRingStart> logger)
    : IHostedService {
    private const string ForgottenMasterKey =
        "This database holds the application's key ring, " + MasterKeys.MasterKeySetting + " is not set, and this host configures "
        + "another place for its key ring (PersistKeysTo…): it would not read what the key ring in the database protects. Set the "
        + "master key the database ran with, or delete the rows of elarion_key_ring when nothing needs them any more.";

    private static readonly byte[] Nothing = [];

    public async Task StartAsync(CancellationToken cancellationToken) {
        // An export of the application's contracts starts the host on a machine without a database or a master key.
        if (BuildTimeExport.IsRunning) return;

        if (KeyRingConfiguration.StaysOnTheMachine(provider)) {
            await WarnOfAKeyRingAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (KeyRingConfiguration.StaysWhereTheHostPutIt(provider)) {
            // Without its master key a host that moved its key ring in would silently go back to the place it left.
            if (await HoldsAKeyRingAsync(cancellationToken).ConfigureAwait(false))
                throw new KeyRingException(KeyRingFailure.Configuration, ForgottenMasterKey);
            return;
        }

        // Said again for a host without the composition entry, whose start check says it first.
        if (KeyRingConfiguration.Gap(provider) is { } gap) throw new KeyRingException(KeyRingFailure.Configuration, gap);

        try {
            Load();
        }
        catch (KeyRingException ex) when (ex.Failure == KeyRingFailure.TableMissing && MigratesAtStart()) {
            // The migrations are registered after this service. Run now they are done before the host takes requests, and
            // their own turn finds nothing left.
            await provider.GetRequiredService<IMigrationRunner>().MigrateAsync(cancellationToken).ConfigureAwait(false);
            Load();
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }

    private void Load() {
        provider.GetRequiredService<IKeyManager>().GetAllKeys();
        // Protecting makes the first key now rather than in a request. A host that may not make keys waits for one that does.
        if (provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value.AutoGenerateKeys)
            provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("Elarion.DataProtection.Start").Protect(Nothing);
    }

    private bool MigratesAtStart() {
        // The migration step's type is internal; it is the one hosted service beside the runner.
        return provider.GetServices<IHostedService>().Any(static service => service.GetType().Namespace == typeof(IMigrationRunner).Namespace
                                                                            && service.GetType().Assembly == typeof(IMigrationRunner).Assembly);
    }

    private async Task WarnOfAKeyRingAsync(CancellationToken cancellationToken) {
        if (await HoldsAKeyRingAsync(cancellationToken).ConfigureAwait(false)) LogClosed(MasterKeys.MasterKeySetting);
    }

    private async Task<bool> HoldsAKeyRingAsync(CancellationToken cancellationToken) {
        try {
            return await store.CountAsync(cancellationToken).ConfigureAwait(false) > 0;
        }
        catch (Exception ex) when (ex is KeyRingException or DbException) {
            LogNotLooked(ex);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message =
        "This database holds a key ring, and {Setting} is not set: secrets that were stored in this database cannot be read here. "
        + "The key ring in the database is left alone, and this host uses the one on this machine.")]
    private partial void LogClosed(string setting);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not look for a key ring in the database.")]
    private partial void LogNotLooked(Exception exception);
}
