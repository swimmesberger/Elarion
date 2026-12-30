using System.Collections;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Stores;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Elarion.WorkerStores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Elarion.Queues;

/// <summary>The queue's side of the test support (FR-029): the worker's own claim and runner, without its loop.</summary>
internal sealed class QueueTestSupport(IServiceProvider services, QueueCatalog catalog) : IQueueTestSupport {
    /// <inheritdoc />
    public async Task<IReadOnlyList<QueueListing>> ListAsync(IServiceProvider scope, Type messageType, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(messageType);
        var consumer = catalog.For(messageType);
        await using var store = QueueStoreCall.Open(scope);
        var sql = await services.GetRequiredService<QueueDatabase>().DialectAsync(store.Session, ct).ConfigureAwait(false);
        IReadOnlyCollection<string> names = [consumer.Name, .. consumer.Aliases];
        var rows = await store.Session.QueryAsync<MessageRow>(
                $"SELECT * FROM {store.Tables.M} WHERE name {sql.In(names)}{TenantLabel.Matches(store.Tenant)} ORDER BY enqueued_on_utc, id", ct)
            .ConfigureAwait(false);
        var listings = new List<QueueListing>(rows.Count);
        foreach (var row in rows) {
            var request = consumer.Outside
                ? consumer.Deserialize!(row.Body, services.GetRequiredService<IElarionJsonSerialization>().Options)
                : await consumer.OpenAsync!(scope, [row.ToStored()], ct).ConfigureAwait(false);
            listings.Add(new QueueListing(row.ToInfo(), request is IMessageBatch ? ((IEnumerable)request).Cast<object>().Single() : request));
        }

        return listings;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<QueueCallReport>> RunDueAsync(IServiceScopeFactory scopes, int maxCalls, CancellationToken ct,
        IReadOnlyList<string>? only = null, Func<QueueCallReport, Task>? ended = null) {
        ArgumentNullException.ThrowIfNull(scopes);
        if (only is { Count: 0 }) return [];

        var options = services.GetRequiredService<IOptionsMonitor<QueuesOptions>>();
        if (options.CurrentValue.RunWorker)
            throw new InvalidOperationException(
                "The due messages cannot run on the test: the host runs its own queue worker, which would race the test for them. Set "
                + "Elarion:Queues:RunWorker to false in the host under test (QueuesOptions.RunWorker).");

        var logger = services.GetService<ILogger<QueueWorker>>() ?? NullLogger<QueueWorker>.Instance;
        var store = await StoreAsync(scopes, options, logger, only, ct).ConfigureAwait(false);
        var roles = new WorkerRoles(services.GetService<IRoleLeaseRegistry>());
        List<QueueCallReport> reports = [];
        var runner = new QueueRunner(roles, options, logger, ct, reports.Add);
        await store.RegisterAsync(ct).ConfigureAwait(false);
        try {
            while (true) {
                ct.ThrowIfCancellationRequested();
                if (await NextAsync(store, options.CurrentValue, roles.Held(), ct).ConfigureAwait(false) is not var (messages, lease)) {
                    // By the test's clock, as the worker's rounds would.
                    if (await store.EndOverAsync().ConfigureAwait(false) > 0 || await store.FreeBlockedAsync().ConfigureAwait(false) > 0) continue;
                    return reports;
                }

                if (reports.Count >= maxCalls) {
                    await store.GiveBackAsync(lease, messages, TimeSpan.Zero, null).ConfigureAwait(false);
                    throw new InvalidOperationException(
                        $"After {maxCalls} calls the message '{messages[0].Name}' of the queue '{messages[0].Queue}' is still due. Does its handler send the same message again?");
                }

                var before = reports.Count;
                await runner.RunAsync(store, lease, catalog.Find(messages[0].Name)!, messages).ConfigureAwait(false);
                if (ended is not null)
                    foreach (var call in reports[before..])
                        await ended(call).ConfigureAwait(false);
            }
        }
        finally {
            await store.UnregisterAsync().ConfigureAwait(false);
        }
    }

    private async Task<(IReadOnlyList<MessageRow> Messages, WorkerLease Lease)?> NextAsync(QueueStoreWorker store, QueuesOptions options,
        IReadOnlyCollection<string> roles, CancellationToken ct) {
        if (catalog.Queues.Count == 0) return null;

        var due = await store.DueAsync([.. catalog.Queues.Select(static queue => queue.Name)], roles, ct).ConfigureAwait(false);
        foreach (var priority in due.GroupBy(queue => QueueWorker.PriorityOf(queue.Queue, options)).OrderByDescending(static group => group.Key)) {
            var names = priority.Select(static queue => queue.Queue).ToList();
            while (names.Count > 0 && await store.FirstDueAsync(names, roles, ct).ConfigureAwait(false) is { } name) {
                var queue = catalog.Queue(name)!;
                foreach (var losses in new[] { Losses.None, Losses.One, Losses.More }) {
                    var batch = losses == Losses.None ? queue.BatchSize : 1;
                    var (messages, _, lease) = await store.ClaimAsync(queue, losses, 1, batch, roles, ct).ConfigureAwait(false);
                    if (messages.Count > 0) return (messages, lease);
                }

                names.Remove(name); // At a limit across nodes, or with another message of the key that runs.
            }
        }

        return null;
    }

    private async Task<QueueStoreWorker> StoreAsync(IServiceScopeFactory scopes, IOptionsMonitor<QueuesOptions> options, ILogger logger,
        IReadOnlyList<string>? only, CancellationToken ct) {
        string? tenant;
        await using (var asked = scopes.CreateAsyncScope()) tenant = asked.ServiceProvider.GetService<ITenantContext>()?.TenantId;
        // In no tenant, where the host keeps stores apart, a session opens on the application's own store only.
        var own = services.GetService<IStoreLoop>() is { } loop && tenant is null ? loop.OwnStore : null;
        await using var scope = (own ?? scopes).CreateAsyncScope();
        var dialect = await services.GetRequiredService<QueueDatabase>()
            .DialectAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>(), ct).ConfigureAwait(false);
        return new QueueStoreWorker(tenant ?? "", own ?? scopes, dialect, own is null ? QueueTables.Default : QueueTables.Own, catalog, options,
            services.GetRequiredService<TimeProvider>(), services.GetRequiredService<QueueHints>(), logger,
            [.. services.GetServices<IConcurrencyFailureClassifier>()], only);
    }
}
