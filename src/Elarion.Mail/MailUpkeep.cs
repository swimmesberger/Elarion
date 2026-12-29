using Elarion.Abstractions.Mail;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.StoreLoop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.Mail;

/// <summary>
/// Ends the mails whose time is over while their account rests (FR-026), and deletes the old ones (FR-047), on every node that runs
/// messages and in every store it serves.
/// </summary>
internal sealed class MailUpkeep(
    IServiceScopeFactory scopes,
    IOptionsMonitor<MailOptions> options,
    IOptions<QueuesOptions> queues,
    TimeProvider time,
    ILogger<MailUpkeep> logger,
    IStoreLoop? stores = null) : BackgroundService {
    private const int Batch = 1000;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!queues.Value.RunWorker) return;

        DateTimeOffset? purged = null;
        while (!stoppingToken.IsCancellationRequested) {
            // On the system's clock: the application's says which times are over, not how long a node waits.
            await Task.Delay(Interval, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (stoppingToken.IsCancellationRequested) return;

            try {
                await ExpireAsync(stoppingToken).ConfigureAwait(false);
                if (purged is { } last && time.GetUtcNow() - last < PurgeInterval) continue;

                purged = time.GetUtcNow();
                await PurgeAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                return;
            }
            catch (Exception ex) {
                // A database that is away for a moment must not end the upkeep.
                logger.LogError(ex, "The upkeep of the mails failed.");
            }
        }
    }

    /// <summary>Ends the mails that wait and are not in doubt once their time is over.</summary>
    public Task ExpireAsync(CancellationToken ct) {
        return EveryStore.RunAsync(stores, scopes, ExpireAsync, logger, "The expiry of the mails", ct);
    }

    /// <summary>Deletes the mails that are older than <see cref="MailOptions.KeepDays"/>, but none that waits or is followed.</summary>
    public Task PurgeAsync(CancellationToken ct) {
        return EveryStore.RunAsync(stores, scopes, PurgeAsync, logger, "The deletion of old mails", ct);
    }

    private async Task ExpireAsync(IServiceScopeFactory store, CancellationToken ct) {
        List<Guid> over;
        await using (var scope = store.CreateAsyncScope())
            over = await scope.ServiceProvider.GetRequiredService<ISqlSession>().QueryValuesAsync<Guid>(
                    $"""
                     SELECT id FROM {MailRow.Table} WHERE state = 'Waiting' AND in_doubt_since IS NULL AND expires_at <= {time.GetUtcNow()}
                     ORDER BY expires_at LIMIT {Batch}
                     """, ct)
                .ConfigureAwait(false);

        foreach (var id in over) {
            await using var scope = store.CreateAsyncScope();
            var services = scope.ServiceProvider;
            await using var work = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
            // The queue tells the mail of the end, as it does for every other one.
            var change = await services.GetRequiredService<IQueueStore>().CancelWaitingAsync(id, ct).ConfigureAwait(false);
            // Someone took the message out behind the mail's back; the record would wait for ever.
            if (change == MessageChange.NotApplicable)
                await services.GetRequiredService<MailRecords>()
                    .EndWaitAsync(id, new MailEnd(MailState.Expired, MailErrorCodes.Expired, "The mail was not sent before it expired."), ct)
                    .ConfigureAwait(false);
            await work.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task PurgeAsync(IServiceScopeFactory store, CancellationToken ct) {
        var now = time.GetUtcNow();
        var before = now - TimeSpan.FromDays(options.CurrentValue.KeepDays);
        // A day more than it is followed: an end that a node missed must not keep a mail for ever.
        var followed = now - MailFollowLayer.Longest - TimeSpan.FromDays(1);
        int deleted;
        do {
            await using var scope = store.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var session = services.GetRequiredService<ISqlSession>();
            await using var work = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
            var old = await session.QueryValuesAsync<Guid>(
                    $"""
                     SELECT id FROM {MailRow.Table}
                     WHERE created_at < {before} AND state <> 'Waiting' AND (accepted_at IS NULL OR follow_ended_at IS NOT NULL OR accepted_at < {followed})
                     ORDER BY created_at LIMIT {Batch}
                     """, ct)
                .ConfigureAwait(false);
            deleted = old.Count;
            if (deleted > 0) {
                // The files by a statement of their own: SQLite follows a foreign key only on a connection that asks for it.
                await session.ExecuteAsync($"DELETE FROM {MailFileRow.Table} WHERE mail_id IN {old}", ct).ConfigureAwait(false);
                await session.ExecuteAsync($"DELETE FROM {MailRow.Table} WHERE id IN {old}", ct).ConfigureAwait(false);
            }

            await work.CommitAsync(ct).ConfigureAwait(false);
        } while (deleted == Batch);
    }
}
