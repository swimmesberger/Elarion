using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.Jobs.Operations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using JobSets = Elarion.Jobs.ElarionPermissionSets.Jobs;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The module Jobs as its package ships it (spec 0082, FR-002, FR-003): its operations, each with a permission of its own
/// named after it, and the permission sets read and operate, as the generated registration contributes them to the
/// host's permission catalog.
/// </summary>
public sealed class JobsModuleCompositionTests {
    // The operations on workflow runs (spec 0083, FR-042) are a part of the module that Elarion.Workflows carries; the
    // module declares their permissions, so its sets hold them whether or not the part is composed.
    private static readonly string[] Reads = [
        JobsModule.List, JobsModule.Get, JobsModule.ListQueues, JobsModule.ListSchedules, JobsModule.ListRuns,
        JobsModule.GetRun, JobsModule.ListDeadMessages, JobsModule.GetDeadMessage
    ];

    private static readonly string[] Changes = [
        JobsModule.Retry, JobsModule.Cancel, JobsModule.RetryMany, JobsModule.CancelMany, JobsModule.PauseQueue,
        JobsModule.ResumeQueue, JobsModule.PauseSchedule, JobsModule.ResumeSchedule, JobsModule.RunScheduleNow,
        JobsModule.CancelRun, JobsModule.RetryRunFrom, JobsModule.AcceptRunChange, JobsModule.SignalRun,
        JobsModule.RetryDeadMessage, JobsModule.RemoveDeadMessage, JobsModule.RetryManyDeadMessages
    ];

    [Fact]
    public void Spec0082_FR013_FR014_TheQueueOperations_AreNamedAsTheSpecNamesThem() {
        JobsModule.ListQueues.Should().Be("jobs.queues.list");
        JobsModule.PauseQueue.Should().Be("jobs.queues.pause");
        JobsModule.ResumeQueue.Should().Be("jobs.queues.resume");
    }

    [Fact]
    public void Spec0122_TheOperationsOnDeadMessages_AreNamedAsTheSpecNamesThem() {
        JobsModule.ListDeadMessages.Should().Be("jobs.deadMessages.list");
        JobsModule.GetDeadMessage.Should().Be("jobs.deadMessages.get");
        JobsModule.RetryDeadMessage.Should().Be("jobs.deadMessages.retry");
        JobsModule.RemoveDeadMessage.Should().Be("jobs.deadMessages.remove");
        JobsModule.RetryManyDeadMessages.Should().Be("jobs.deadMessages.retryMany");
    }

    [Fact]
    public void Spec0083_FR042_TheRunOperations_AreNamedAsTheSpecNamesThem() {
        JobsModule.ListRuns.Should().Be("workflows.runs.list");
        JobsModule.GetRun.Should().Be("workflows.runs.get");
        JobsModule.CancelRun.Should().Be("workflows.runs.cancel");
        JobsModule.RetryRunFrom.Should().Be("workflows.runs.retryFrom");
        JobsModule.AcceptRunChange.Should().Be("workflows.runs.acceptChange");
        JobsModule.SignalRun.Should().Be("workflows.runs.signal");
    }

    [Fact]
    public void Spec0082_FR002_FR003_TheModule_DeclaresAPermissionPerOperation_AndTheSetsReadAndOperate() {
        var services = new ServiceCollection();
        JobsModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddElarionAuthorization();
        using var provider = services.BuildServiceProvider();

        var module = provider.GetRequiredService<IPermissionCatalog>().Modules.Single(static m => m.Module == "Jobs");

        module.Permissions.Select(static entry => entry.Permission).Should().BeEquivalentTo(Reads.Concat(Changes));
        JobSets.Read.Should().Be("jobs:read");
        JobSets.Operate.Should().Be("jobs:operate");
        module.PermissionSets.Single(static set => set.Id == JobSets.Read).Permissions.Should().BeEquivalentTo(Reads);
        module.PermissionSets.Single(static set => set.Id == JobSets.Operate).Permissions
            .Should().BeEquivalentTo(Reads.Concat(Changes));
    }

    [Fact]
    public void Spec0082_FR002_NoRoleHoldsAPermissionOfTheModule_UntilTheHostGrantsIt() {
        var services = new ServiceCollection();
        JobsModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddElarionAuthorization(static grants => grants.Grant("operator", JobSets.Read));
        using var provider = services.BuildServiceProvider();
        var grants = provider.GetRequiredService<IPermissionGrants>();

        foreach (var permission in Reads.Concat(Changes)) {
            grants.Holds(User("clerk"), permission).Should().BeFalse(permission);
            grants.Holds(User("operator"), permission).Should().Be(Reads.Contains(permission), permission);
        }
    }

    private static Authorization.FakeCurrentUser User(string role) {
        return new Authorization.FakeCurrentUser { IsAuthenticated = true, Roles = [role] };
    }
}
