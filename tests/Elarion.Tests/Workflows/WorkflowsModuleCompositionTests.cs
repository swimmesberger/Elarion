using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.ClientEvents;
using Elarion.Jobs.Operations;
using Elarion.Workflows.Operations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using WorkflowSets = Elarion.Workflows.ElarionPermissionSets.Workflows;

namespace Elarion.Tests.Workflows;

/// <summary>
/// The module Workflows as its package ships it (spec 0165, FR-008 to FR-010): the operations on runs under the names they
/// always had, each with a permission of its own, and the sets read and operate, apart from those of the module Jobs.
/// </summary>
public sealed class WorkflowsModuleCompositionTests {
    private static readonly string[] Reads = [WorkflowsModule.ListWorkflows, WorkflowsModule.ListRuns, WorkflowsModule.GetRun];

    private static readonly string[] Changes = [
        WorkflowsModule.CancelRun, WorkflowsModule.CancelRuns, WorkflowsModule.RetryRun, WorkflowsModule.RetryRuns,
        WorkflowsModule.RetryRunFrom, WorkflowsModule.AcceptRunChange, WorkflowsModule.AcceptRunChanges, WorkflowsModule.SignalRun
    ];

    [Fact]
    public void Spec0165_FR008_TheOperationsOnRuns_HaveTheirNames() {
        WorkflowsModule.ListRuns.Should().Be("workflows.runs.list");
        WorkflowsModule.GetRun.Should().Be("workflows.runs.get");
        WorkflowsModule.CancelRun.Should().Be("workflows.runs.cancel");
        WorkflowsModule.RetryRunFrom.Should().Be("workflows.runs.retryFrom");
        WorkflowsModule.AcceptRunChange.Should().Be("workflows.runs.acceptChange");
        WorkflowsModule.SignalRun.Should().Be("workflows.runs.signal");
        WorkflowsModule.ListWorkflows.Should().Be("workflows.list");
        WorkflowsModule.RetryRun.Should().Be("workflows.runs.retry");
        WorkflowsModule.RetryRuns.Should().Be("workflows.runs.retryMany");
        WorkflowsModule.AcceptRunChanges.Should().Be("workflows.runs.acceptChangeMany");
        WorkflowsModule.CancelRuns.Should().Be("workflows.runs.cancelMany");
    }

    [Fact]
    public void Spec0165_FR010_FR029_TheModule_DeclaresAPermissionPerOperation_AndOneForAllTenants_InASetOfItsOwn() {
        var module = Catalog(static services => WorkflowsModuleElarionModuleServices.ConfigureDefaultServices(services)).Single();

        module.Module.Should().Be("Workflows");
        module.Permissions.Select(static entry => entry.Permission).Should().BeEquivalentTo([.. Reads, .. Changes, "workflows.allTenants"]);
        WorkflowSets.Read.Should().Be("workflows:read");
        WorkflowSets.Operate.Should().Be("workflows:operate");
        module.PermissionSets.Single(static set => set.Id == WorkflowSets.Read).Permissions.Should().BeEquivalentTo(Reads);
        module.PermissionSets.Single(static set => set.Id == WorkflowSets.Operate).Permissions
            .Should().BeEquivalentTo(Reads.Concat(Changes));
        WorkflowSets.AllTenants.Should().Be("workflows:allTenants");
        module.PermissionSets.Single(static set => set.Id == WorkflowSets.AllTenants).Permissions
            .Should().BeEquivalentTo(WorkflowsModule.AllTenants);
    }

    [Fact]
    public void Spec0165_FR029_TheTopicOfTheRuns_AsksForThePermissionForAllTenants() {
        var services = new ServiceCollection();
        WorkflowsClientEventExtensions.AddWorkflowsClientEvents(services);
        using var provider = services.BuildServiceProvider();

        var topic = provider.GetRequiredService<ClientEventTopicCatalog>().FindByName("workflows.changed")!;

        topic.PerTenant.Should().BeTrue();
        topic.AllTenantsPermission.Should().Be(WorkflowsModule.AllTenants);
    }

    [Fact]
    public void Spec0165_FR008_TheModuleJobs_KnowsNothingOfRuns() {
        var jobs = Catalog(static services => JobsModuleElarionModuleServices.ConfigureDefaultServices(services)).Single();

        jobs.Permissions.Select(static entry => entry.Permission).Should().NotContain(static p => p.StartsWith("workflows", StringComparison.Ordinal));
        jobs.PermissionSets.SelectMany(static set => set.Permissions)
            .Should().NotContain(static p => p.StartsWith("workflows", StringComparison.Ordinal));
    }

    private static IReadOnlyList<PermissionCatalogModule> Catalog(Action<IServiceCollection> module) {
        var services = new ServiceCollection();
        module(services);
        services.AddElarionAuthorization();
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IPermissionCatalog>().Modules;
    }
}
