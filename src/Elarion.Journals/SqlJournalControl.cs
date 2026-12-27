using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Journals;

/// <summary><see cref="IJournalControl"/> on the scope's SQL session.</summary>
internal sealed class SqlJournalControl(IServiceProvider services, JournalCatalog catalog, SqlJournalStore journals, TimeProvider time) : IJournalControl {
    /// <summary>Every consumer with its rearmost slice, and the one that waits the longest.</summary>
    internal static SqlStatement States(JournalTables tables) {
        return new SqlStatement(
            $"""
             SELECT c.name, c.journal, c.paused_on_utc, c.pause_note, c.lost_from, c.lost_to, j.last_number,
                    (SELECT min(s.position) FROM {tables.S} s WHERE s.consumer = c.name) AS position,
                    (SELECT max(s.held_until) FROM {tables.S} s WHERE s.consumer = c.name) AS held_until,
                    (SELECT s.hold_reason FROM {tables.S} s WHERE s.consumer = c.name AND s.held_until IS NOT NULL
                     ORDER BY s.held_until DESC LIMIT 1) AS hold_reason
             FROM {tables.C} c JOIN {tables.J} j ON j.name = c.journal
             WHERE c.renamed_to IS NULL ORDER BY c.journal, c.name
             """);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<JournalConsumerInfo>> ListAsync(CancellationToken ct = default) {
        await using var store = JournalStoreCall.Open(services);
        var states = await store.Session.QueryAsync<ConsumerState>(States(store.Tables), ct).ConfigureAwait(false);
        var counts = await store.Services.GetRequiredService<IQueueStore>()
            .CountAsync(new MessageFilter { NamePrefix = JournalConsumerDescriptor.PrivateQueuePrefix }, ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        return [
            .. states.Select(state => {
                var failed = counts.Where(count => QueuesOf(state.Name).Contains(count.Name, StringComparer.Ordinal)).ToArray();
                var held = state.HeldUntil > now;
                return new JournalConsumerInfo {
                    Name = state.Name, Journal = state.Journal, IsConsumed = catalog.Consumer(state.Name) is not null, Position = state.Position,
                    End = state.LastNumber, Waiting = failed.Where(static count => count.State != MessageState.Dead).Sum(static count => count.Messages),
                    Dead = failed.Where(static count => count.State == MessageState.Dead).Sum(static count => count.Messages),
                    PausedAt = state.PausedOnUtc, PauseNote = state.PauseNote, HeldUntil = held ? state.HeldUntil : null,
                    HoldReason = held ? state.HoldReason : null, LostFrom = state.LostFrom, LostTo = state.LostTo
                };
            })
        ];
    }

    /// <inheritdoc />
    public async ValueTask<bool> PauseAsync(string consumer, string? note = null, CancellationToken ct = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        await using var store = JournalStoreCall.Open(services);
        var paused = await store.Session.ExecuteAsync(
                $"""
                 UPDATE {store.Tables.C} SET paused_on_utc = coalesce(paused_on_utc, {time.GetUtcNow()}), pause_note = {note}
                 WHERE name = {consumer} AND renamed_to IS NULL
                 """, ct)
            .ConfigureAwait(false) > 0;
        if (paused) Changed(store);
        return paused;
    }

    /// <inheritdoc />
    public async ValueTask<bool> ResumeAsync(string consumer, CancellationToken ct = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        await using var store = JournalStoreCall.Open(services);
        await using var unit = await BeginAsync(store, ct).ConfigureAwait(false);
        var resumed = await store.Session.ExecuteAsync(
                $"""
                 UPDATE {store.Tables.C} SET paused_on_utc = NULL, pause_note = NULL, lost_from = NULL, lost_to = NULL, revision = revision + 1
                 WHERE name = {consumer} AND renamed_to IS NULL
                 """, ct)
            .ConfigureAwait(false) > 0;
        if (!resumed) return false;

        await store.Session.ExecuteAsync(
                $"UPDATE {store.Tables.S} SET held_until = NULL, hold_reason = NULL WHERE consumer = {consumer} AND held_until IS NOT NULL", ct)
            .ConfigureAwait(false);
        Changed(store);
        await unit.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<bool> ResetAsync(string consumer, JournalStart start, CancellationToken ct = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        await using var store = JournalStoreCall.Open(services);
        await using var unit = await BeginAsync(store, ct).ConfigureAwait(false);
        var journal = await store.Session.QueryValueOrDefaultAsync<string>($"SELECT journal FROM {store.Tables.C} WHERE name = {consumer} AND renamed_to IS NULL", ct)
            .ConfigureAwait(false);
        if (journal is null) return false;

        var steps = await journals.StepsAsync(store, ct).ConfigureAwait(false);
        var last = await steps.StepToEndAsync(store.Session, journal, ct).ConfigureAwait(false);
        var position = start == JournalStart.End ? last : await steps.BeforeFirstAsync(store.Session, journal, last, ct).ConfigureAwait(false);
        // The slices before the queue: a run that just moves a position has them locked until what it sends is there to be removed.
        await store.Session.ExecuteAsync(
                $"""
                 UPDATE {store.Tables.S} SET position = {position}, version = version + 1, has_failed = {false}, careful = 0, trying = NULL,
                     running = {false}, losses = 0, held_until = NULL, hold_reason = NULL
                 WHERE consumer = {consumer}
                 """, ct)
            .ConfigureAwait(false);
        await store.Session.ExecuteAsync(
                $"UPDATE {store.Tables.C} SET lost_from = NULL, lost_to = NULL, revision = revision + 1 WHERE name = {consumer}", ct)
            .ConfigureAwait(false);
        var queue = store.Services.GetRequiredService<IQueueStore>();
        foreach (var name in QueuesOf(consumer)) await queue.RemoveAllAsync(name, ct).ConfigureAwait(false);
        Changed(store);
        await unit.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    private string[] QueuesOf(string consumer) {
        return catalog.Consumer(consumer) is { } known ? JournalPrivateQueues.NamesOf(known) : [JournalPrivateQueues.NameOf(consumer)];
    }

    private static ValueTask<IUnitOfWorkScope> BeginAsync(JournalStoreCall store, CancellationToken ct) {
        return store.Services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct);
    }

    private static void Changed(JournalStoreCall store) {
        store.Services.GetRequiredService<JournalCommitted>().Changed(store.Key);
    }
}
