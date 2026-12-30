using Elarion.Abstractions.Protection;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// Encrypts, when the host starts, every device key that rests in the clear or under a retired or revoked key of the key
/// ring, and says how many keys do not open (ADR-0262). A host that allows device keys and has no
/// <see cref="IColumnProtector"/> does not start, nor does one that has stored keys and does not allow them: its devices
/// would all be refused without a word.
/// </summary>
/// <remarks>
/// It runs on every node at every start: it reads the whole table, and writes only what needs it. What it does not reach
/// is encrypted when the device's key is read, or at the next start, so nothing but the missing protector fails the
/// start: a damaged row or a slow database must not keep the other devices offline.
/// </remarks>
internal sealed class DeviceKeyProtectionStart(
    DeviceStores stores,
    ILogger<DeviceKeyProtectionStart> logger,
    DeviceOptions options,
    IColumnProtector? protector = null) : IHostedService {
    private const int PageSize = 500;

    private static readonly SqlStatement AllColumns = SqlStatement.Verbatim(DeviceKeyRowSqlMapper.Columns.All);

    // Bounds the start on a database that answers slowly; ten thousand keys take a few seconds.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken) {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(Timeout);
        if (!options.AllowDeviceKeys) {
            await RefuseStoredKeysAsync(cancellationToken, bounded.Token).ConfigureAwait(false);
            return;
        }

        if (protector is null) throw new InvalidOperationException(DeviceKeyCipher.MissingProtector);

        var progress = new Progress();
        try {
            await ProtectAllAsync(new DeviceKeyCipher(protector), progress, bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            throw;
        }
        catch (Exception ex) {
            logger.LogError(ex,
                "Encrypting the stored device keys did not finish; the rest is encrypted when it is read or at the next start.");
        }

        if (progress.FromClear > 0)
            logger.LogWarning(
                "Encrypted {Count} device keys that rested in the clear. Backups taken before still contain them, and they "
                + "still work: pair a device again to replace a key that may have been read.", progress.FromClear);
        if (progress.Reprotected > 0)
            logger.LogInformation("Encrypted {Count} device keys again under the current key of the key ring.",
                progress.Reprotected);
        if (progress.Unreadable > 0)
            logger.LogError(progress.FirstFailure,
                "{Count} stored device keys do not open, and their devices cannot sign in: check that the host uses the key "
                + "ring they were encrypted with. The rows were left unchanged.", progress.Unreadable);
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }

    private async Task RefuseStoredKeysAsync(CancellationToken stopping, CancellationToken bounded) {
        bool stored;
        try {
            var any = false;
            await stores.EveryAsync(async (services, token) => {
                await using var session = await services.GetRequiredService<ISqlDatabase>().OpenSessionAsync(token)
                    .ConfigureAwait(false);
                if (await session.QueryValueAsync<bool>($"SELECT EXISTS (SELECT 1 FROM {DeviceKeyRow.Table})", token)
                        .ConfigureAwait(false))
                    Volatile.Write(ref any, true);
            }, "Looking for stored device keys", bounded).ConfigureAwait(false);
            stored = any;
        }
        catch (Exception ex) when (!stopping.IsCancellationRequested) {
            // Nobody signs in with a key either way, so a database that does not answer yet is no reason to stay down.
            logger.LogError(ex, "Whether device keys are stored, which this host does not allow, could not be read.");
            return;
        }

        if (stored)
            throw new InvalidOperationException(
                "The database holds device keys, and their devices could not sign in. " + DeviceOptions.DeviceKeysNotAllowed);
    }

    private Task ProtectAllAsync(DeviceKeyCipher cipher, Progress progress, CancellationToken cancellationToken) {
        return stores.EveryAsync((services, token) => ProtectAsync(services, cipher, progress, token),
            "Encrypting the stored device keys", cancellationToken);
    }

    private static async Task ProtectAsync(IServiceProvider services, DeviceKeyCipher cipher, Progress progress,
        CancellationToken cancellationToken) {
        var database = services.GetRequiredService<ISqlDatabase>();
        var after = "";
        while (true) {
            // One transaction per page, so a large fleet does not wait for the disk once per device. The order is the
            // same on every node, so two starting nodes wait for each other and do not deadlock.
            await using var transaction = await database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var page = await transaction.QueryAsync<DeviceKeyRow>(
                    $"""
                     SELECT {AllColumns} FROM {DeviceKeyRow.Table}
                     WHERE device_id > {after} ORDER BY device_id LIMIT {PageSize}
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
            var fromClear = 0;
            var reprotected = 0;
            foreach (var row in page) {
                OpenedDeviceKey opened;
                try {
                    opened = cipher.Open(row);
                }
                catch (ColumnProtectionException ex) {
                    progress.Add(0, 0, ex);
                    continue;
                }

                if (!opened.NeedsRewrite
                    || !await cipher.RewriteAsync(transaction, row, opened.Key, cancellationToken).ConfigureAwait(false))
                    continue;
                if (row.Key is null) reprotected++;
                else fromClear++;
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            progress.Add(fromClear, reprotected);
            if (page.Count < PageSize) return;
            after = page[^1].DeviceId;
        }
    }

    // Kept outside the work, so what was done before a failure is still reported.
    private sealed class Progress {
        public int FromClear { get; private set; }

        public int Reprotected { get; private set; }

        public int Unreadable { get; private set; }

        public Exception? FirstFailure { get; private set; }

        // Several stores are converted at once.
        public void Add(int fromClear, int reprotected, Exception? failure = null) {
            lock (this) {
                FromClear += fromClear;
                Reprotected += reprotected;
                if (failure is null) return;
                Unreadable++;
                FirstFailure ??= failure;
            }
        }
    }
}
