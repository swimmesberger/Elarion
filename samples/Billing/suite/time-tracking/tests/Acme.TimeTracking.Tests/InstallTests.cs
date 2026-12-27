using Acme.TimeTracking.Contract;
using Elarion.Abstractions.Paging;
using Elarion.Migrations;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acme.TimeTracking.Tests;

/// <summary>
/// The install test and the module's own scenarios: the module, composed alone into its reference host with a stub of
/// its port, migrates a fresh PostgreSQL in its own stream, starts, and books time. The tests skip without a container
/// runtime.
/// </summary>
[Trait("Category", "Integration")]
public sealed class InstallTests(ReferenceHost host) : IClassFixture<ReferenceHost> {
    private static readonly DateOnly Monday = new(2026, 12, 7);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheModule_MigratesAFreshDatabase_InItsOwnStream() {
        host.SkipWhenUnavailable();

        var validation = await host.Services.GetRequiredService<IMigrationRunner>().ValidateAsync(Ct);

        Assert.True(validation.IsValid);
        Assert.Empty(validation.Pending);
    }

    [Fact]
    public async Task BookedTime_IsListed_WithTheTargetsNameAndTheTask() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(ReferenceHost.Admin, Ct);

        var task = await scope.SendAsync<AddTaskCommand, TimeTask>(
            new AddTaskCommand { TargetId = "t-1", Name = "Design" }, Ct);
        var booked = await scope.SendAsync<BookTimeCommand, TimeEntry>(
            new BookTimeCommand { TargetId = "t-1", Day = Monday, Minutes = 90, TaskId = task.Value.Id, Note = " sketches " },
            Ct);
        var listed = await scope.SendAsync<ListTimeEntriesQuery, OffsetPage<TimeEntry>>(new ListTimeEntriesQuery(), Ct);

        Assert.True(booked.IsSuccess);
        var entry = Assert.Single(listed.Value.Items);
        Assert.Equal(("First target", "Design", 90, "sketches"), (entry.TargetName, entry.TaskName, entry.Minutes, entry.Note));
    }   // rolled back

    [Fact]
    public async Task Booking_InAnApplicationThatConsumesNoTimeBooked_Succeeds_AndAnnouncesIt() {
        // The module announces TimeBooked whether or not the application reacts; composed alone, nobody does. The event is
        // kept for its days, so a consumer that comes later can still read it.
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(ReferenceHost.Admin, Ct);

        var booked = await scope.SendAsync<BookTimeCommand, TimeEntry>(
            new BookTimeCommand { TargetId = "t-2", Day = Monday, Minutes = 30 }, Ct);
        var announced = await scope.Events.PublishedAsync<TimeBooked>(Ct);

        Assert.True(booked.IsSuccess);
        Assert.Equal(30, Assert.Single(announced).Event.Minutes);
    }

    [Fact]
    public async Task ATargetThePortDoesNotKnow_IsRefused() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(ReferenceHost.Admin, Ct);

        var booked = await scope.SendAsync<BookTimeCommand, TimeEntry>(
            new BookTimeCommand { TargetId = "nowhere", Day = Monday, Minutes = 30 }, Ct);

        Assert.Equal("time_tracking.target_unknown", booked.Error.Code);
    }

    [Fact]
    public async Task ATaskOfAnotherTarget_IsRefused() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(ReferenceHost.Admin, Ct);

        var task = await scope.SendAsync<AddTaskCommand, TimeTask>(
            new AddTaskCommand { TargetId = "t-1", Name = "Design" }, Ct);
        var booked = await scope.SendAsync<BookTimeCommand, TimeEntry>(
            new BookTimeCommand { TargetId = "t-2", Day = Monday, Minutes = 30, TaskId = task.Value.Id }, Ct);

        Assert.Equal("time_tracking.task_unknown", booked.Error.Code);
    }

    [Fact]
    public async Task ATaskNameATargetHasAlready_IsRefused() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(ReferenceHost.Admin, Ct);

        await scope.SendAsync<AddTaskCommand, TimeTask>(new AddTaskCommand { TargetId = "t-1", Name = "Design" }, Ct);
        var again = await scope.SendAsync<AddTaskCommand, TimeTask>(
            new AddTaskCommand { TargetId = "t-1", Name = "Design" }, Ct);

        Assert.Equal("time_tracking.task_name_taken", again.Error.Code);
    }

    [Fact]
    public async Task NoMinutes_AreRefused() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(ReferenceHost.Admin, Ct);

        var booked = await scope.SendAsync<BookTimeCommand, TimeEntry>(
            new BookTimeCommand { TargetId = "t-1", Day = Monday, Minutes = 0 }, Ct);

        Assert.False(booked.IsSuccess);
        Assert.Equal(Elarion.Abstractions.ErrorKind.Validation, booked.Error.Kind);
    }

    [Fact]
    public async Task TheTargetSearch_AsksThePort() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(ReferenceHost.Admin, Ct);

        var found = await scope.SendAsync<SearchTargetsQuery, TargetList>(new SearchTargetsQuery("second"), Ct);

        Assert.Equal(["t-2"], found.Value.Targets.Select(static target => target.Id));
    }

    [Fact]
    public async Task ACallerWithoutThePermission_IsRefused() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(cancellationToken: Ct);

        var booked = await scope.SendAsync<BookTimeCommand, TimeEntry>(
            new BookTimeCommand { TargetId = "t-1", Day = Monday, Minutes = 30 }, Ct);

        Assert.False(booked.IsSuccess, "an anonymous caller holds no permission");
    }
}
