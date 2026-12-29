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
    private static readonly string[] Reads = [
        JobsModule.List, JobsModule.Get, JobsModule.ListQueues, JobsModule.ListSchedules, JobsModule.ListDeadMessages,
        JobsModule.GetDeadMessage
    ];

    private static readonly string[] Changes = [
        JobsModule.Retry, JobsModule.Cancel, JobsModule.RetryMany, JobsModule.CancelMany, JobsModule.PauseQueue,
        JobsModule.ResumeQueue, JobsModule.PauseSchedule, JobsModule.ResumeSchedule, JobsModule.RunScheduleNow,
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
    public void Spec0082_FR002_FR003_FR047_TheModule_DeclaresAPermissionPerOperation_AndOneForAllTenants_InASetOfItsOwn() {
        var services = new ServiceCollection();
        JobsModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddElarionAuthorization();
        using var provider = services.BuildServiceProvider();

        var module = provider.GetRequiredService<IPermissionCatalog>().Modules.Single(static m => m.Module == "Jobs");

        module.Permissions.Select(static entry => entry.Permission).Should().BeEquivalentTo([.. Reads, .. Changes, "jobs.allTenants"]);
        JobSets.Read.Should().Be("jobs:read");
        JobSets.Operate.Should().Be("jobs:operate");
        module.PermissionSets.Single(static set => set.Id == JobSets.Read).Permissions.Should().BeEquivalentTo(Reads);
        module.PermissionSets.Single(static set => set.Id == JobSets.Operate).Permissions
            .Should().BeEquivalentTo(Reads.Concat(Changes));
        JobSets.AllTenants.Should().Be("jobs:allTenants");
        module.PermissionSets.Single(static set => set.Id == JobSets.AllTenants).Permissions.Should().BeEquivalentTo(JobsModule.AllTenants);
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
