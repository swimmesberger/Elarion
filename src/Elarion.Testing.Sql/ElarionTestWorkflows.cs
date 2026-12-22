using Elarion.Abstractions.Workflows;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Testing.Sql;

/// <summary>
/// The workflow runs of the host under test (spec 0083, FR-040): a run with its steps, read as committed after
/// <see cref="ElarionTestJobs.RunDueAsync(CancellationToken)"/> advanced it, through <see cref="IWorkflows"/> in a scope
/// of its own. Under a store per tenant, <see cref="TenantStoreTestFixture.WorkflowsIn"/> reads the runs of one tenant.
/// </summary>
/// <example>
/// <code>
/// var start = await host.RunInScopeAsync((services, ct) =&gt; services.GetRequiredService&lt;IWorkflows&gt;()
///     .StartAsync&lt;Fulfilment, Order&gt;(order, "order:7", ct).AsTask());
/// await host.Jobs.RunDueAsync();
/// var run = await host.Workflows.GetAsync(start.RunId);
/// run!.Steps.Select(s =&gt; s.Name).Should().Equal("reserve", "@signal:payment#1");
/// </code>
/// </example>
public sealed class ElarionTestWorkflows {
    private readonly ElarionTestFixture _fixture;
    private readonly string? _tenantId;

    internal ElarionTestWorkflows(ElarionTestFixture fixture, string? tenantId) {
        _fixture = fixture;
        _tenantId = tenantId;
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
