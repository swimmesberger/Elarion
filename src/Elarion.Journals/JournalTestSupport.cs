using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.AmbientTenant;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.WorkerStores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Elarion.Journals;

/// <summary>The journals' side of the test support (FR-030): the worker's own look and runner, without its loop.</summary>
internal sealed class JournalTestSupport(IServiceProvider services, JournalCatalog catalog, JournalDatabase database) : IJournalTestSupport {
    /// <inheritdoc />
    public async Task<IReadOnlyList<JournalListing>> ListAsync(IServiceProvider scope, Type journalType, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(journalType);
        var journal = catalog.For(journalType).Descriptor.Name;
        var reader = scope.GetRequiredService<IJournalStore>();
        return [.. (await ListAsync(scope, journal, ct).ConfigureAwait(false)).Select(entry => new JournalListing(entry, reader.Read(journal, entry)))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredEntry>> ListAsync(IServiceProvider scope, string journal, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(journal);
        await using var store = JournalStoreCall.Open(scope);
        var tenant = TenantLabel.Matches(store.Tenant);
        var numbered = await store.Session.QueryAsync<EntryRow>(
                $"""
                 SELECT * FROM {store.Tables.E} WHERE part IN (SELECT part FROM {store.Tables.P} WHERE journal = {journal}){tenant} ORDER BY number
                 """, ct)
            .ConfigureAwait(false);
        var waiting = await store.Session.QueryAsync<EntryRow>(
                $"""
                 SELECT seq AS number, id, name, bucket, key, body, tenant_id, trace_parent, appended_on_utc FROM {store.Tables.I}
                 WHERE journal = {journal}{tenant} ORDER BY seq
                 """, ct)
            .ConfigureAwait(false);
        return [.. numbered.Select(static row => row.ToStored("")), .. waiting.Select(static row => row.ToStored("") with { Number = null })];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<JournalCallReport>> RunAsync(IServiceScopeFactory scopes, int maxCalls, CancellationToken ct,
        IReadOnlyCollection<string>? only = null) {
        ArgumentNullException.ThrowIfNull(scopes);
        if (services.GetRequiredService<JournalWorker>().Runs)
            throw new InvalidOperationException(
                "The consumers of the journals cannot run on the test: the host runs its own worker, which would race the test for the entries. "
                + "Set Elarion:Journals:RunWorker to false in the host under test (JournalsOptions.RunWorker).");

        if (catalog.Consumers.Count == 0) return [];

        var options = services.GetRequiredService<IOptionsMonitor<JournalsOptions>>();
        var logger = services.GetService<ILogger<JournalWorker>>() ?? NullLogger<JournalWorker>.Instance;
        var store = await StoreAsync(scopes, options, logger, ct).ConfigureAwait(false);
        var queues = services.GetRequiredService<IQueueTestSupport>();
        string[] failed = [.. catalog.Consumers.Where(consumer => only?.Contains(consumer.Name) != false).SelectMany(JournalPrivateQueues.NamesOf)];
        List<JournalCallReport> reports = [];
        var roles = new WorkerRoles(services.GetService<IRoleLeaseRegistry>());
        var runner = new JournalRunner(roles, options, services.GetRequiredService<TimeProvider>(), logger, ct, reports.Add);
        try {
            while (true) {
                ct.ThrowIfCancellationRequested();
                List<(WatchedSlice Slice, EntryPage? Page)> due = [];
                List<WatchedSlice> others = [];
                await store.PollAsync((slice, page) => {
                    if (only?.Contains(slice.Consumer.Descriptor.Name) != false) due.Add((slice, page));
                    else others.Add(slice);
                    return true;
                }, true, ct).ConfigureAwait(false);
                foreach (var slice in others) store.Ended(slice, true);
                foreach (var (slice, page) in due) await runner.RunAsync(store, store.Lease, slice, page).ConfigureAwait(false);

                var calls = reports.Count >= maxCalls
                    ? []
                    : await queues.RunDueAsync(scopes, maxCalls - reports.Count, ct, failed).ConfigureAwait(false);
                reports.AddRange(calls.Select(static call => new JournalCallReport(
                    call.Name[JournalConsumerDescriptor.PrivateQueuePrefix.Length..], call.Ids, call.Request, call.Attempt, call.Error, true)));
                if (due.Count == 0 && calls.Count == 0) {
                    await store.FlushAsync(ct).ConfigureAwait(false);
                    return reports;
                }

                if (reports.Count >= maxCalls)
                    throw new InvalidOperationException(
                        $"After {maxCalls} calls the consumer '{reports[^1].Consumer}' still has entries. Does it append to the journal it reads?");
            }
        }
        finally {
            await store.UnregisterAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Forget() {
        database.Forget();
    }

    private async Task<JournalStoreWorker> StoreAsync(IServiceScopeFactory scopes, IOptionsMonitor<JournalsOptions> options, ILogger logger,
        CancellationToken ct) {
        string? tenant;
        await using (var asked = scopes.CreateAsyncScope()) tenant = asked.ServiceProvider.GetService<ITenantContext>()?.TenantId;
        // In no tenant, where the host keeps stores apart, a session opens on the application's own store only.
        var own = services.GetService<IStoreLoop>() is { } loop && tenant is null ? loop.OwnStore : null;
        await using var scope = (own ?? scopes).CreateAsyncScope();
        var dialect = await database.DialectAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>(), ct).ConfigureAwait(false);
        return new JournalStoreWorker(tenant ?? "", own ?? scopes, dialect, own is null ? JournalTables.Default : JournalTables.Own, catalog, database, options,
            services.GetRequiredService<TimeProvider>(), services.GetRequiredService<JournalHints>(), logger,
            [.. services.GetServices<IConcurrencyFailureClassifier>()]);
    }
}
