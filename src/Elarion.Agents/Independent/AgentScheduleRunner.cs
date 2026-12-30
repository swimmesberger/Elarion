using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Sql;
using Microsoft.Extensions.Logging;

namespace Elarion.Agents.Independent;

/// <summary>
/// The handler of the message of an agent's schedule: it makes the task and sends the message for the time after, in one
/// transaction (FR-021). The row holds the next time and decides; a message that comes too early sends itself again.
/// </summary>
internal sealed class AgentScheduleRunner(
    IUnitOfWork unitOfWork,
    AgentTaskStore tasks,
    AgentTaskMessages messages,
    AgentAccounts accounts,
    IMessageContext message,
    TimeProvider time,
    ILogger<AgentScheduleRunner> logger) {
    /// <summary>Handles the message of an agent.</summary>
    public async ValueTask<AppError?> RunAsync(Guid serviceAccountId, CancellationToken ct) {
        // Read before the lock, as at the start of a task: the account may be in another store.
        var canAct = accounts.Enabled && await accounts.SignInAsync(serviceAccountId, null, ct).ConfigureAwait(false) is not null;
        await using var unit = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false);
        if (await tasks.LockAgentAsync(serviceAccountId, ct).ConfigureAwait(false) is { IsOn: true, NextAt: { } due, Schedule: { } schedule }) {
            var now = time.GetUtcNow();
            var next = due <= now ? schedule.NextAfter(now) : due;
            if (due <= now) {
                // Times nobody could act at lead to nothing, then or later (FR-022).
                if (canAct) await tasks.AddScheduledAsync(serviceAccountId, ct).ConfigureAwait(false);
                await tasks.SetNextAsync(serviceAccountId, next, ct).ConfigureAwait(false);
                if (next is null) logger.LogWarning("The schedule of the agent {ServiceAccountId} does not come any more.", serviceAccountId);
            }

            if (next is { } at) await messages.SendScheduleAsync(serviceAccountId, at, ct).ConfigureAwait(false);
        }

        await message.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
        await unit.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return null;
    }
}
