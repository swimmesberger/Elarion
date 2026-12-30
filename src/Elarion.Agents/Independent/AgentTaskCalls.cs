using System.Diagnostics;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Agents.Independent;

/// <summary>
/// The calls of one attempt. Each is recorded before it runs, by one statement that asks whether the task still runs, in this
/// attempt, and nobody asked it to stop (FR-034, FR-043).
/// </summary>
/// <remarks>A runtime calls back on threads of its own and several calls at once, so each statement has a scope of its own.</remarks>
internal sealed class AgentTaskCalls(AgentTaskRow task, ActivityContext trace, IServiceScopeFactory store, IServiceProvider services,
    CancellationTokenSource stop) : IUnattendedCalls {
    private int _number;
    private AgentTaskOutcome? _stopped;

    /// <summary>How the task ends that was stopped; no further call begins then.</summary>
    public AgentTaskOutcome? Stopped => Volatile.Read(ref _stopped);

    /// <summary>Lets no further call begin and ends the turn. The first reason counts.</summary>
    public void Stop(AgentTaskOutcome outcome) {
        if (Interlocked.CompareExchange(ref _stopped, outcome, null) is not null) return;
        try {
            stop.Cancel();
        }
        catch (ObjectDisposedException) {
            // The turn has ended, and a runtime called once more.
        }
    }

    /// <inheritdoc />
    public async ValueTask<UnattendedCall?> BeginAsync(AgentTool tool, AgentCallKind kind, CancellationToken ct) {
        if (Stopped is not null) return null;

        var number = Interlocked.Increment(ref _number);
        await using var scope = store.CreateAsyncScope();
        var time = scope.ServiceProvider.GetRequiredService<TimeProvider>();
        // FOR SHARE, not FOR KEY SHARE: a stop is an ordinary update, which has to wait for this statement or be seen by it.
        var recorded = await scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync(
                $"""
                 INSERT INTO elarion_agent_task_steps (task_id, attempt, number, operation, kind, started_at, refused)
                 SELECT id, {task.Attempt}, {number}, {tool.Operation}, {AgentStepKinds.Of(kind)}, {time.GetUtcNow()}, false
                 FROM elarion_agent_tasks
                 WHERE id = {task.Id} AND state = {AgentTaskStates.Running} AND attempt = {task.Attempt} AND NOT stop_asked
                 FOR SHARE
                 """, ct)
            .ConfigureAwait(false);
        if (recorded == 0) return Cancel("Somebody stopped the task.");

        var accounts = scope.ServiceProvider.GetRequiredService<AgentAccounts>();
        var principal = accounts.Enabled
            ? await accounts.SignInAsync(task.ServiceAccountId, task.Id, ct).ConfigureAwait(false)
            : null;
        if (principal is not null)
            return new UnattendedCall(number, principal, task.Id, trace, new StoreServices(services, store));

        await EndAsync(number, AgentTaskErrors.Stopped, refused: true).ConfigureAwait(false);
        return Cancel(accounts.Enabled
            ? "The agent's service account cannot act: it is gone, disabled or accepts app passwords."
            : $"The configuration keeps independent agents off ({IndependentAgentsOptions.EnabledKey}).");
    }

    /// <inheritdoc />
    public ValueTask EndAsync(UnattendedCall call, string? errorCode, bool refused) => EndAsync(call.Number, errorCode, refused);

    private async ValueTask EndAsync(int number, string? errorCode, bool refused) {
        await using var scope = store.CreateAsyncScope();
        var time = scope.ServiceProvider.GetRequiredService<TimeProvider>();
        await scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync(
                $"""
                 UPDATE elarion_agent_task_steps
                 SET ended_at = {time.GetUtcNow()}, error_code = {errorCode}, refused = {refused}
                 WHERE task_id = {task.Id} AND attempt = {task.Attempt} AND number = {number}
                 """, CancellationToken.None)
            .ConfigureAwait(false);
    }

    private UnattendedCall? Cancel(string reason) {
        Stop(new AgentTaskOutcome(AgentTaskStates.Cancelled, AgentTaskErrors.Cancelled(reason)));
        return null;
    }

    // The invoker makes the scope of a call from what it is handed: here one of the store the task is in.
    private sealed class StoreServices(IServiceProvider services, IServiceScopeFactory store) : IServiceProvider {
        public object? GetService(Type serviceType) {
            return serviceType == typeof(IServiceScopeFactory) ? store : services.GetService(serviceType);
        }
    }
}
