using Elarion.Abstractions.Stores;
using Elarion.AppPasswords;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.StoreLoop;
using Elarion.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elarion.Agents.Independent;

/// <summary>
/// What a node that runs messages does for the tasks when it starts and once an hour, in each store it serves: it deletes the
/// conversations a dead process left, the ended tasks past their time and the purpose of an account that is gone (FR-058), and
/// sends a message for each task that has been open for an hour and for each schedule, so none stays without one for good.
/// </summary>
internal sealed class AgentTaskUpkeep(
    IServiceScopeFactory scopes,
    AgentsOptions options,
    IOptions<QueuesOptions> queues,
    TimeProvider time,
    ILogger<AgentTaskUpkeep> logger,
    IStoreLoop? stores = null) : BackgroundService {
    private const int BatchSize = 500;

    /// <summary>How often the upkeep runs after the start of the node.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!queues.Value.RunWorker) return;

        using var timer = OwnFlow.Start(time, static clock => new PeriodicTimer(Interval, clock));
        do {
            try {
                await RunAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                return;
            }
            catch (Exception ex) {
                // A database that is away for a moment must not end the upkeep.
                logger.LogError(ex, "The upkeep of the agent tasks failed; it runs again in {Interval}.", Interval);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    /// <summary>Runs the upkeep once in every store the node serves.</summary>
    public Task RunAsync(CancellationToken ct) {
        return EveryStore.RunAsync(stores, scopes, async (store, token) => {
            await ForgetConversationsAsync(store, token).ConfigureAwait(false);
            await PurgeAsync(store, token).ConfigureAwait(false);
            await DeletePurposesAsync(store, token).ConfigureAwait(false);
            await SendAgainAsync(store, token).ConfigureAwait(false);
        }, logger, "The upkeep of the agent tasks", ct);
    }

    private static async Task ForgetConversationsAsync(IServiceScopeFactory store, CancellationToken ct) {
        await using var scope = store.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var left = await session.QueryAsync<AgentTaskRow>(
                $"""
                 SELECT {AgentTaskRow.Columns} FROM elarion_agent_tasks
                 WHERE ended_at IS NOT NULL AND session_id IS NOT NULL ORDER BY ended_at LIMIT {BatchSize}
                 """, ct)
            .ConfigureAwait(false);
        if (left.Count == 0) return;

        var conversations = scope.ServiceProvider.GetRequiredService<AgentTaskConversations>();
        var key = StoreScope.In(scope.ServiceProvider).Key;
        foreach (var task in left)
            if (await conversations.ForgetAsync(task.Id, task.Attempt, key).ConfigureAwait(false))
                await session.ExecuteAsync($"UPDATE elarion_agent_tasks SET session_id = NULL WHERE id = {task.Id}", ct)
                    .ConfigureAwait(false);
    }

    private async Task PurgeAsync(IServiceScopeFactory store, CancellationToken ct) {
        var before = time.GetUtcNow() - options.Independent!.Limits.KeepFor;
        await using var scope = store.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var purged = 0;
        int deleted;
        do {
            // The row is what still names a conversation, so it stays until that is gone.
            deleted = await session.ExecuteAsync(
                    $"""
                     DELETE FROM elarion_agent_tasks WHERE id IN (
                         SELECT id FROM elarion_agent_tasks
                         WHERE ended_at < {before} AND session_id IS NULL ORDER BY ended_at LIMIT {BatchSize})
                     """, ct)
                .ConfigureAwait(false);
            purged += deleted;
        } while (deleted == BatchSize);

        if (purged > 0) logger.LogInformation("Deleted {Count} ended agent task(s) past their time.", purged);
    }

    private static async Task DeletePurposesAsync(IServiceScopeFactory store, CancellationToken ct) {
        await using var scope = store.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var accounts = scope.ServiceProvider.GetRequiredService<IServiceAccounts>();
        foreach (var id in await session.QueryValuesAsync<Guid>(
                     $"SELECT service_account_id FROM elarion_independent_agents", ct).ConfigureAwait(false)) {
            if (await accounts.FindAsync(id, ct).ConfigureAwait(false) is not null) continue;

            // Its open tasks end first, each when its turn comes, and say why.
            await session.ExecuteAsync(
                    $"""
                     DELETE FROM elarion_independent_agents WHERE service_account_id = {id} AND NOT EXISTS (
                         SELECT 1 FROM elarion_agent_tasks WHERE service_account_id = {id} AND ended_at IS NULL)
                     """, ct)
                .ConfigureAwait(false);
        }
    }

    private async Task SendAgainAsync(IServiceScopeFactory store, CancellationToken ct) {
        var now = time.GetUtcNow();
        await using var scope = store.CreateAsyncScope();
        var open = await scope.ServiceProvider.GetRequiredService<ISqlSession>().QueryValuesAsync<Guid>(
                $"SELECT id FROM elarion_agent_tasks WHERE ended_at IS NULL AND given_at < {now - Interval} ORDER BY given_at", ct)
            .ConfigureAwait(false);
        var messages = scope.ServiceProvider.GetRequiredService<AgentTaskMessages>();
        // Nothing where one waits already, but for a start that finds the same limit once more.
        foreach (var id in open) await messages.SendAsync(id, now, ct).ConfigureAwait(false);

        var scheduled = await scope.ServiceProvider.GetRequiredService<ISqlSession>().QueryAsync<IndependentAgentRow>(
                $"SELECT {IndependentAgentRow.Columns} FROM elarion_independent_agents WHERE next_at IS NOT NULL", ct)
            .ConfigureAwait(false);
        foreach (var agent in scheduled)
            await messages.SendScheduleAsync(agent.ServiceAccountId, agent.NextAt!.Value, ct).ConfigureAwait(false);
    }
}
