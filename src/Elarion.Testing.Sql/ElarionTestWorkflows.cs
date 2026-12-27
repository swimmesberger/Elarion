using Elarion.Abstractions.Workflows;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Testing.Sql;

/// <summary>
/// The workflow runs of the host under test (spec 0083, FR-040): <see cref="RunDueAsync"/> lets them go on, on the calling
/// test, and <see cref="GetAsync"/> reads a run with its steps. Under a store per tenant,
/// <see cref="TenantStoreTestFixture.WorkflowsIn"/> gives both for one tenant.
/// </summary>
/// <example>
/// <code>
/// var start = await host.RunInScopeAsync((services, ct) =&gt; services.GetRequiredService&lt;IWorkflows&gt;()
///     .StartAsync&lt;Fulfilment, Order&gt;(order, "order:7", ct).AsTask());
/// await host.Workflows.RunDueAsync();
/// var run = await host.Workflows.GetAsync(start.RunId);
/// run!.Steps.Select(s =&gt; s.Name).Should().Equal("reserve", "@signal:payment#1");
/// </code>
/// </example>
public sealed class ElarionTestWorkflows {
    private const int MaxRounds = 1000;

    private readonly ElarionTestFixture _fixture;
    private readonly string? _tenantId;

    internal ElarionTestWorkflows(ElarionTestFixture fixture, string? tenantId) {
        _fixture = fixture;
        _tenantId = tenantId;
    }

    /// <summary>
    /// Lets the runs go on until nothing is due: it runs the due messages, which advance the runs, and the due jobs, which are
    /// steps of theirs, and again what those made due. After each advance the run's method is replayed from its start against
    /// the run's record, and a method that asks for steps that differ from the record fails the test (FR-041). A failure of a
    /// run or a step does not throw: read it from the run.
    /// </summary>
    /// <remarks>
    /// Everything else that is due in the queues and the job store runs too. <see cref="ElarionTestQueues.RunDueAsync"/> and
    /// <see cref="ElarionTestJobs.RunDueAsync(CancellationToken)"/> run one of the two and answer what ran.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the claims and the token of a running handler.</param>
    /// <exception cref="InvalidOperationException">
    /// The host composes no workflow store, or runs its own workers; or something is due again and again; or a workflow's method
    /// asked for steps that differ from its run's record, which the message names.
    /// </exception>
    public async Task RunDueAsync(CancellationToken cancellationToken = default) {
        await using (var scope = _fixture.CreateScope(null, _tenantId)) Workflows(scope.ServiceProvider);
        var queues = new ElarionTestQueues(_fixture, _tenantId);
        var jobs = new ElarionTestJobs(_fixture, _tenantId);
        for (var round = 0; round < MaxRounds; round++) {
            await queues.RunDueAsync(cancellationToken: cancellationToken);
            // Only a job can make a message due now.
            if ((await jobs.RunDueAsync(cancellationToken)).Count == 0) return;
        }

        throw new InvalidOperationException(
            $"After {MaxRounds} rounds the workflow runs still have jobs to run. Does a workflow's method loop over a step?");
    }

    /// <summary>
    /// Moves the host's clock by <paramref name="by"/>, starts the schedules whose time came due, those of workflows among them,
    /// and lets the runs go on as <see cref="RunDueAsync"/> does: a delay that ended, a wait that timed out, a retry.
    /// </summary>
    /// <param name="by">How far the clock moves; zero starts what is due now.</param>
    /// <param name="cancellationToken">Cancels the claims and the token of a running handler.</param>
    /// <exception cref="InvalidOperationException">
    /// The host's <see cref="TimeProvider"/> is not a <c>FakeTimeProvider</c>; or as for <see cref="RunDueAsync"/>.
    /// </exception>
    public async Task AdvanceAsync(TimeSpan by, CancellationToken cancellationToken = default) {
        await new ElarionTestJobs(_fixture, _tenantId).AdvanceAsync(by, cancellationToken);
        await RunDueAsync(cancellationToken);
    }

    /// <summary>The run with <paramref name="runId"/> and its steps in order, or <see langword="null"/> when there is none.</summary>
    /// <exception cref="InvalidOperationException">The host has no workflow store.</exception>
    public async Task<WorkflowRunInfo?> GetAsync(Guid runId, CancellationToken cancellationToken = default) {
        await using var scope = _fixture.CreateScope(null, _tenantId);
        return await Workflows(scope.ServiceProvider).GetAsync(runId, cancellationToken);
    }

    /// <summary>
    /// The latest run of <typeparamref name="TWorkflow"/> with <paramref name="key"/> and its steps, or
    /// <see langword="null"/> when there is none.
    /// </summary>
    /// <exception cref="InvalidOperationException">The host has no workflow store.</exception>
    public async Task<WorkflowRunInfo?> FindAsync<TWorkflow>(string key, CancellationToken cancellationToken = default)
        where TWorkflow : class {
        ArgumentNullException.ThrowIfNull(key);
        await using var scope = _fixture.CreateScope(null, _tenantId);
        return await Workflows(scope.ServiceProvider).FindAsync<TWorkflow>(key, cancellationToken);
    }

    private static IWorkflows Workflows(IServiceProvider services) {
        return services.GetService<IWorkflows>()
               ?? throw new InvalidOperationException(
                   "The host under test has no workflow store: reference Elarion.Workflows and name a SQL database, or "
                   + "register it with AddElarionWorkflows.");
    }
}
