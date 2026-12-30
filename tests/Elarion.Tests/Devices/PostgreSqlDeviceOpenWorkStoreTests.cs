using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Devices;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Elarion.Tests.Devices.DeviceOpenWorkContractTests;

namespace Elarion.Tests.Devices;

/// <summary>What spec 0121 asks of configurations and commands on PostgreSQL alone: units of work, events, several nodes.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlDeviceOpenWorkStoreTests(PostgreSqlDevicesFixture fixture)
    : IClassFixture<PostgreSqlDevicesFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.Sql, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    public async Task FR002_FR011_AChangeAndACommand_AreInTheCallersUnitOfWork_AndReachTheLinkAfterIt(StoreHost kind, bool commit) {
        var host = await fixture.GetHostAsync(kind);
        await using var peer = fixture.CreatePeer(host, static _ => { });
        await using var node = await LinkNode.StartAsync(peer.Services);
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        var target = new RecordingTarget();
        await using var link = await node.Links.OpenAsync(IdentityOf(device), target, Ct);
        link.Start(1);
        Guid command;

        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await scope.Get<IDeviceConfigurations>().ChangedAsync(device.Id, Ct)).IsSuccess.Should().BeTrue();
            command = (await scope.Get<IDeviceCommands>().SendAsync(device.Id, new Blink(), cancellationToken: Ct)).Value;
            (await scope.Get<IDeviceCommands>().FindAsync(command, Ct)).Should().NotBeNull("the caller sees its own writes");
            await node.RoundAsync();
            target.Sent.Should().BeEmpty("nothing is committed");
            if (commit) await unitOfWork.CommitAsync(Ct);
            else await unitOfWork.RollbackAsync(Ct);
        }

        if (commit) await Eventually(() => target.Versions.SequenceEqual([2]) && target.Commands.SequenceEqual([command]));
        else {
            await node.RoundAsync();
            target.Sent.Should().BeEmpty();
            (await caller.Commands.FindAsync(command, Ct)).Should().BeNull();
            (await caller.Configurations.FindAsync(device.Id, Ct))!.Wanted.Should().Be(1);
        }
    }

    // ADR-0322: the round of the only node is long, so a link looks by itself for what waits behind a paused queue.
    [Fact]
    public async Task OnTheOnlyNode_ACommandBehindAPausedQueue_ReachesTheLinkSoonAfterThatGoesOn() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql,
            static services => services.AddElarionNodeHints(static options => options.SeveralNodes = false));
        await using var node = await LinkNode.StartAsync(host.Services);
        await using var caller = new DeviceCaller(host.Services);
        var control = caller.Services.GetRequiredService<IQueueControl>();
        var device = await caller.ConfiguredAsync();
        var target = new RecordingTarget();
        await using var link = await node.Links.OpenAsync(IdentityOf(device), target, Ct);
        link.Start(1);
        await control.PauseAsync(DeviceCommandLayer.QueueName, "maintenance", Ct);
        var command = await caller.SendAsync(device.Id, new Blink());
        await Task.Delay(300, Ct);
        target.Commands.Should().BeEmpty();
        await control.ResumeAsync(DeviceCommandLayer.QueueName, Ct);
        var resumedAt = caller.Now;

        await Eventually(() => {
            caller.Time.Advance(TimeSpan.FromSeconds(1));
            return target.Commands.Count > 0;
        });

        target.Commands.Should().Equal(command);
        (caller.Now - resumedAt).Should().BeLessThan(DeviceLinks.OnlyNodeInterval / 2);
    }

    [Fact]
    public async Task FR028_AReportThatIsRolledBack_ChangesNeitherVersionNorCommand() {
        await using var host = await EventsHostAsync();
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        var command = await caller.SendAsync(device.Id, new OpenValve());

        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await scope.Get<IDevices>().ReportAsync(device.Id, new DeviceReport {
                Configuration = new() { Applied = 1 }, Command = new() { Id = command, State = ClientCommandState.Succeeded }
            }, Ct)).IsSuccess.Should().BeTrue();
            await unitOfWork.RollbackAsync(Ct);
        }

        (await caller.StateAsync(command)).Should().Be(ClientCommandState.Waiting);
        (await caller.Configurations.FindAsync(device.Id, Ct))!.Applied.Should().BeNull();
    }

    // A scope that holds one connection and waits for a second stops the host when as many of them run as the pool has.
    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task ADevicesScope_NeedsOneConnection(StoreHost kind) {
        await using var host = fixture.CreatePeer(await fixture.GetHostAsync(kind), poolSize: 1);
        string id;
        Guid command;
        await using (var operators = new DeviceCaller(host.Services)) {
            id = (await operators.ConfiguredAsync()).Id;
            command = await operators.SendAsync(id, new OpenValve());
            (await operators.Configurations.ChangedAsync(id, Ct)).IsSuccess.Should().BeTrue();
        }

        await using (var device = new DeviceCaller(host.Services)) {
            (await device.Devices.TakeOpenWorkAsync(id, cancellationToken: Ct)).Value.Command!.Id.Should().Be(command);
            await device.ReportAsync(id, new DeviceReport {
                SoftwareVersion = "2", Configuration = new() { Applied = 2 },
                Command = new() { Id = command, State = ClientCommandState.Failed, Error = "stuck" }
            });
        }

        await using var caller = new DeviceCaller(host.Services);
        (await caller.StateAsync(command)).Should().Be(ClientCommandState.Failed);
        (await caller.Devices.BlockAsync(id, Ct)).IsSuccess.Should().BeTrue();
        (await caller.Devices.FindAsync(id, Ct))!.State.Should().Be(DeviceState.Blocked);
    }

    [Fact]
    public async Task FR018_EachEnd_PublishesItsEventOnce() {
        await using var host = await EventsHostAsync();
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        var done = await caller.SendAsync(device.Id, new OpenValve());
        await caller.TakeAsync(device.Id);
        await caller.ReportAsync(device.Id, Outcome(done, ClientCommandState.Succeeded, """{"percent":1}"""));
        await caller.ReportAsync(device.Id, Outcome(done, ClientCommandState.Succeeded, """{"percent":1}"""));
        var replaced = await caller.SendAsync(device.Id, new Blink());
        var cancelled = await caller.SendAsync(device.Id, new Blink());
        await caller.Commands.CancelAsync(cancelled, Ct);

        Ended(host).Select(static ended => (ended.CommandId, ended.State)).Should().Equal(
            (done, ClientCommandState.Succeeded), (replaced, ClientCommandState.Cancelled), (cancelled, ClientCommandState.Cancelled));
        Ended(host)[0].Result!.Value.GetProperty("percent").GetInt32().Should().Be(1);
        Ended(host)[0].Kind.Should().Be(DeviceKindsUnderTest.Configured);
    }

    // FR-018, FR-019: more than one batch, looked at by several nodes at once.
    [Fact]
    public async Task SeveralNodes_EndWhatIsOverdue_EachCommandOnce() {
        await using var host = await EventsHostAsync();
        await using var caller = new DeviceCaller(host.Services);
        var expected = new List<Guid>();
        for (var index = 0; index < 12; index++) {
            var device = await caller.ConfiguredAsync();
            for (var command = 0; command < 60; command++) expected.Add(await caller.SendAsync(device.Id, new OpenValve()));
        }

        var queue = host.Services.GetRequiredService<QueueWorker>();
        caller.Time.Advance(TimeSpan.FromHours(1));
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(queue.EndOverAsync, Ct)));
        await queue.EndOverAsync();

        Ended(host).Where(ended => expected.Contains(ended.CommandId)).Should().HaveCount(expected.Count)
            .And.OnlyHaveUniqueItems(static ended => ended.CommandId)
            .And.OnlyContain(static ended => ended.State == ClientCommandState.Expired);
    }

    // FR-014: whoever asks at the same moment, one command is out.
    [Fact]
    public async Task ManyReaders_SendOneCommandAtATime() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        for (var index = 0; index < 5; index++) await caller.SendAsync(device.Id, new OpenValve { Percent = index });

        for (var index = 0; index < 5; index++) {
            var taken = await Task.WhenAll(Enumerable.Range(0, 12).Select(async _ => {
                await using var one = new DeviceCaller(host.Services);
                return (await one.TakeAsync(device.Id)).Command!;
            }));
            taken.Select(static command => command.Id).Distinct().Should().ContainSingle();
            taken[0].Arguments.GetProperty("percent").GetInt32().Should().Be(index);
            await caller.ReportAsync(device.Id, Outcome(taken[0].Id, ClientCommandState.Succeeded));
        }
    }

    // FR-032, on another node, by the hint and by the round when the hint is lost.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALinkOnAnotherNode_IsReplaced_AndWoken(bool hints) {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        Action<IServiceCollection> configure = hints ? static _ => { } : static services => services.ReplaceNodeHints(new LostHints());
        await using var first = fixture.CreatePeer(host, configure);
        await using var second = fixture.CreatePeer(host, configure);
        await using var here = await LinkNode.StartAsync(first.Services);
        await using var there = await LinkNode.StartAsync(second.Services);
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        var older = new RecordingTarget();
        await using var link = await here.Links.OpenAsync(IdentityOf(device), older, Ct);
        link.Start(1);

        var command = await caller.SendAsync(device.Id, new OpenValve());
        if (!hints) await here.RoundAsync();
        await Eventually(() => older.Commands.SequenceEqual([command]));
        var newer = new RecordingTarget();
        await using var next = await there.Links.OpenAsync(IdentityOf(device), newer, Ct);
        next.Start(1);
        if (!hints) await here.RoundAsync();

        await Eventually(() => older.Replaced && newer.Commands.SequenceEqual([command]));
    }

    // FR-008 in the caller's unit of work: a statement that fails in the source does not end it.
    [Fact]
    public async Task ASourceWhoseStatementFails_DoesNotEndTheCallersUnitOfWork() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        caller.Contents.Set(device.Id, static services => {
            services.GetRequiredService<ISqlSession>().ExecuteAsync($"SELECT 1 FROM no_such_table").GetAwaiter().GetResult();
            return DeviceErrors.NotFound;
        });

        await using var scope = host.CreateScope();
        await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        (await scope.Get<IDevices>().TakeOpenWorkAsync(device.Id, cancellationToken: Ct)).Value.Configuration.Should().BeNull();
        (await scope.Get<IDevices>().RenameAsync(device.Id, "still works", Ct)).IsSuccess.Should().BeTrue();
        await unitOfWork.CommitAsync(Ct);

        (await caller.Devices.FindAsync(device.Id, Ct))!.Name.Should().Be("still works");
    }

    private Task<StoreTestHost> EventsHostAsync() {
        return fixture.CreateHostAsync(StoreHost.Sql, static services => PublishedEvents.Add(services));
    }

    private static IReadOnlyList<DeviceCommandEnded> Ended(StoreTestHost host) {
        return [.. host.Services.GetRequiredService<PublishedEvents>().All.Select(static item => item.Event).OfType<DeviceCommandEnded>()];
    }
}

/// <summary>FR-048: versions and commands are in the tenant's store and commit with its data.</summary>
[Trait("Category", "Integration")]
public sealed class TenantStoreDeviceOpenWorkTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheyAreInTheTenantsStore_AndALinkOfAnyTenantIsServed() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        await using var host = TenantHost.Create(services => {
            services.AddLogging();
            services.AddElarionTenantStores(PostgreSqlTenantStores.On(catalog));
            services.AddSeveralNodes();
            services.AddSingleton<TimeProvider>(DeviceClock.Create());
            services.AddElarionPostgreSqlDevices();
            DeviceKindsUnderTest.Add(services);
            PublishedEvents.Add(services);
        });
        await host.MigrateAsync(Ct);
        foreach (var tenant in new[] { "acme", "beta" }) await host.Stores.ProvisionAsync(tenant, cancellationToken: Ct);
        await using var node = await LinkNode.StartAsync(host.Services);
        await using var acme = new DeviceCaller(host.Services, "acme");
        await using var beta = new DeviceCaller(host.Services, "beta");
        await using var nobody = new DeviceCaller(host.Services);
        var ofAcme = await acme.ConfiguredAsync();
        var ofBeta = await beta.ConfiguredAsync();
        var ofNobody = await nobody.ConfiguredAsync();
        var target = new RecordingTarget();
        await using var link = await node.Links.OpenAsync(IdentityOf(ofAcme), target, Ct);
        link.Start(null);
        await Eventually(() => target.Versions.SequenceEqual([1]));

        await using (var handler = new DeviceCaller(host.Services, "acme")) {
            await using var unitOfWork = await handler.Services.GetRequiredService<IUnitOfWork>()
                .BeginAsync(UnitOfWorkOptions.Default, Ct);
            await handler.SendAsync(ofAcme.Id, new OpenValve());
            (await handler.Configurations.ChangedAsync(ofAcme.Id, Ct)).IsSuccess.Should().BeTrue();
            await unitOfWork.RollbackAsync(Ct);
        }

        await node.RoundAsync();
        target.Commands.Should().BeEmpty("the tenant's unit of work was rolled back");
        var command = await acme.SendAsync(ofAcme.Id, new OpenValve());
        var elsewhere = await beta.SendAsync(ofBeta.Id, new OpenValve());
        await node.RoundAsync();
        await Eventually(() => target.Commands.SequenceEqual([command]));

        acme.Time.Advance(TimeSpan.FromHours(1));
        await host.Services.GetRequiredService<QueueWorker>().EndOverAsync();
        // The link looks at the same moment, and whichever of the two comes first ends it.
        await Eventually(async () => await acme.StateAsync(command) == ClientCommandState.Expired);
        (await beta.StateAsync(elsewhere)).Should().Be(ClientCommandState.Expired);
        host.Services.GetRequiredService<PublishedEvents>().All.Where(static item => item.Event is DeviceCommandEnded)
            .Select(static item => (item.Tenant, ((DeviceCommandEnded)item.Event).CommandId))
            .Should().BeEquivalentTo([("acme", command), ("beta", elsewhere)]);

        // ADR-0294: the system scope reaches one tenant's store by a call, and refuses two before it writes to the first.
        await using (var system = new DeviceCaller(host.Services)) {
            using var every = system.Services.GetRequiredService<ITenantContext>().SystemScope();
            var before = (await acme.Configurations.FindAsync(ofAcme.Id, Ct))!.Wanted;
            var both = async () => await system.Configurations.ChangedAsync([ofAcme.Id, ofBeta.Id], Ct);
            await both.Should().ThrowAsync<TenantScopeViolationException>().WithMessage("*several tenants*");
            (await acme.Configurations.FindAsync(ofAcme.Id, Ct))!.Wanted.Should().Be(before);
            (await system.Configurations.ChangedAsync(ofAcme.Id, Ct)).IsSuccess.Should().BeTrue();
            (await acme.Configurations.FindAsync(ofAcme.Id, Ct))!.Wanted.Should().Be(before + 1);
        }

        // A device in no tenant has no store for them, and works otherwise.
        (await nobody.Commands.SendAsync(ofNobody.Id, new OpenValve(), cancellationToken: Ct)).Error.Code
            .Should().Be(DeviceErrorCodes.CommandUnsupported);
        (await nobody.TakeAsync(ofNobody.Id)).IsEmpty.Should().BeTrue();
        await nobody.ReportAsync(ofNobody.Id, new DeviceReport { SoftwareVersion = "1", Configuration = new() { Applied = 1 } });
    }
}
