using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Workflows;

/// <summary>
/// The dispatch of the job of a workflow's schedule (spec 0083, FR-047): it starts a run of the workflow with the input the
/// schedule created and the schedule's name as the run's key, in a transaction that also marks the job done.
/// </summary>
/// <remarks>
/// <para>
/// Start and end commit together, as a job's handler that runs in its transaction does: the job that started a run never
/// runs again, and one taken over by another worker rolls back its start (<see cref="JobRun.CompleteAsync"/> throws).
/// </para>
/// <para>
/// A run of the key that is open answers the start (FR-006): the fire changes nothing and the job succeeds, so no run
/// starts while the last one is open. The schedule's rules come first: a fire while the schedule's last job still waits is
/// covered by it, and the schedule's job, keyed by its name, never runs twice at once.
/// </para>
/// </remarks>
internal static class WorkflowScheduleStart {
    /// <summary>Starts the run of <paramref name="workflow"/> for the schedule's job of the scope.</summary>
    public static async ValueTask<AppError?> RunAsync(IServiceProvider services, WorkflowDescriptor workflow, string key,
        object input, CancellationToken ct) {
        // A schedule's job runs on behalf of the application, as every job does (ADR-0141).
        using var call = ApplicationCall.Begin();
        var job = services.GetRequiredService<JobRun>();
        var workflows = services.GetRequiredService<SqlWorkflows>();
        await using var scope = await services.GetRequiredService<IUnitOfWork>().BeginAsync(default, ct).ConfigureAwait(false);
        job.StartTransactionRun();
        await workflows.StartAsync(workflow.WorkflowType, input, key, ct).ConfigureAwait(false);
        // Once the start is written, the job is done: a cancellation that arrives now must not throw it away.
        await job.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
        await scope.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return null;
    }
}
