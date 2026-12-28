using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Devices;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>What spec 0121 says of configurations, commands and links, for every store (FR-001 to FR-023, FR-032, FR-050).</summary>
public abstract class DeviceOpenWorkContractTests {
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract Task<IServiceProvider> ServicesAsync();

    private protected async Task<DeviceCaller> CallerAsync(string? tenant = null) {
        return new DeviceCaller(await ServicesAsync(), tenant);
    }

    [Fact]
    public async Task FR003_FR005_ADevice_GetsTheNewestConfiguration_UntilItAppliedIt() {
        await using var caller = await CallerAsync();
        var device = await caller.ConfiguredAsync();

        (await caller.Configurations.FindAsync(device.Id, Ct)).Should().Be(new DeviceConfigurationState { Wanted = 1 });
        var first = (await caller.TakeAsync(device.Id)).Configuration!;
        first.Version.Should().Be(1, "nobody changed anything yet");
        first.Content.GetProperty("text").GetString().Should().Be("on");
        (await caller.TakeAsync(device.Id)).Configuration.Should().NotBeNull("it was not applied");
        await caller.ReportAsync(device.Id, new DeviceReport { Configuration = new() { Applied = 1 } });
        (await caller.TakeAsync(device.Id)).IsEmpty.Should().BeTrue();
        (await caller.Configurations.FindAsync(device.Id, Ct)).Should().Be(
            new DeviceConfigurationState { Wanted = 1, Applied = 1, AppliedAt = caller.Now });

        caller.Contents.Set(device.Id, "off");
        (await caller.Configurations.ChangedAsync(device.Id, Ct)).IsSuccess.Should().BeTrue();
        (await caller.Configurations.ChangedAsync(device.Id, Ct)).IsSuccess.Should().BeTrue();

        var newest = (await caller.TakeAsync(device.Id)).Configuration!;
        newest.Version.Should().Be(3);
        newest.Content.GetProperty("text").GetString().Should().Be("off");
    }

    [Fact]
    public async Task FR002_AChange_IsForAllDevicesOrNone() {
        await using var caller = await CallerAsync();
        var one = await caller.ConfiguredAsync();
        var two = await caller.ConfiguredAsync();
        var other = await caller.CreateAsync(DeviceKindsUnderTest.Limited);

        (await caller.Configurations.ChangedAsync([one.Id, "nobody"], Ct)).Error.Code.Should().Be(DeviceErrorCodes.NotFound);
        (await caller.Configurations.ChangedAsync([one.Id, other.Id], Ct)).Error.Code
            .Should().Be(DeviceErrorCodes.NotConfigured);
        (await WantedAsync(one)).Should().Be(1);
        (await caller.Configurations.ChangedAsync([one.Id, two.Id, one.Id], Ct)).IsSuccess.Should().BeTrue();
        (await caller.Configurations.ChangedAsync([], Ct)).IsSuccess.Should().BeTrue();

        (await WantedAsync(one)).Should().Be(2);
        (await WantedAsync(two)).Should().Be(2);
        (await caller.Configurations.FindAsync(other.Id, Ct)).Should().BeNull();
        (await caller.Configurations.FindAsync("nobody", Ct)).Should().BeNull();

        async Task<long> WantedAsync(Device device) {
            return (await caller.Configurations.FindAsync(device.Id, Ct))!.Wanted;
        }
    }

    [Fact]
    public async Task FR006_ADeviceThatIsAheadOfTheServer_GetsAVersionItDoesNotHave() {
        await using var caller = await CallerAsync();
        var device = await caller.ConfiguredAsync();

        await caller.ReportAsync(device.Id, new DeviceReport { Configuration = new() { Applied = 9 } });

        (await caller.TakeAsync(device.Id)).Configuration!.Version.Should().Be(10);
    }

    // One device must not be able to use up the numbers: a change of others in the same call would fail with it.
    [Fact]
    public async Task FR006_AVersionNobodyCanGoBeyond_IsRefused() {
        await using var caller = await CallerAsync();
        var device = await caller.ConfiguredAsync();
        foreach (var said in new DeviceConfigurationReport[] {
                     new() { Applied = long.MaxValue }, new() { Applied = 1L << 53 }, new() { Failed = long.MaxValue }
                 })
            (await caller.Devices.ReportAsync(device.Id, new DeviceReport { Configuration = said }, Ct)).Error.Code
                .Should().Be(DeviceErrorCodes.ReportInvalid);

        await caller.ReportAsync(device.Id,
            new DeviceReport { Configuration = new() { Applied = DeviceConfigurationLimits.MaxVersion } });
        (await caller.Configurations.ChangedAsync(device.Id, Ct)).IsSuccess.Should().BeTrue();
        (await caller.Configurations.FindAsync(device.Id, Ct))!.Wanted.Should().Be(DeviceConfigurationLimits.MaxVersion + 2);
    }

    // Spec 0120, FR-029.
    [Fact]
    public async Task FR007_ADeviceWhoseVersionsFailWithoutEnd_FillsNoTable() {
        await using var caller = await CallerAsync();
        var device = await caller.ConfiguredAsync();

        for (var version = 1; version <= 120; version++)
            await caller.ReportAsync(device.Id,
                new DeviceReport { Configuration = new() { Failed = version, Error = "no such pin" } });

        (await caller.Devices.ListHistoryAsync(device.Id, new DeviceHistoryQuery { Limit = DeviceHistoryQuery.MaxLimit }, Ct))
            .Items.Count(static entry => entry.Kind == DeviceHistoryKinds.ConfigurationFailed).Should().BeLessThanOrEqualTo(100);
        (await caller.Configurations.FindAsync(device.Id, Ct))!.Failed.Should().Be(120, "what is wrong now is known all the same");
    }

    [Fact]
    public async Task FR007_AVersionThatFailed_IsNotedOnce_AndAnsweredAgainOnlyAfterAStart() {
        await using var caller = await CallerAsync();
        var device = await caller.ConfiguredAsync();
        var failed = new DeviceReport { Configuration = new() { Failed = 1, Error = "no such pin" } };

        await caller.ReportAsync(device.Id, failed);
        await caller.ReportAsync(device.Id, failed);

        (await caller.Configurations.FindAsync(device.Id, Ct)).Should().Be(new DeviceConfigurationState {
            Wanted = 1, Failed = 1, FailedAt = caller.Now, Error = "no such pin"
        });
        (await caller.Devices.ListHistoryAsync(device.Id, cancellationToken: Ct)).Items
            .Where(static entry => entry.Kind == DeviceHistoryKinds.ConfigurationFailed).Should().ContainSingle()
            .Which.Message.Should().Be("1: no such pin");
        (await caller.TakeAsync(device.Id)).Configuration.Should().BeNull();
        (await caller.TakeAsync(device.Id, started: true)).Configuration!.Version.Should().Be(1);
        await caller.Configurations.ChangedAsync(device.Id, Ct);
        (await caller.TakeAsync(device.Id)).Configuration!.Version.Should().Be(2);
        await caller.ReportAsync(device.Id, new DeviceReport { Configuration = new() { Applied = 2 } });
        (await caller.Configurations.FindAsync(device.Id, Ct))!.Failed.Should().BeNull();
    }

    [Fact]
    public async Task FR008_ASourceThatFails_KeepsNothingElseBack() {
        await using var caller = await CallerAsync();
        var device = await caller.ConfiguredAsync();
        var command = await caller.SendAsync(device.Id, new OpenValve { Percent = 1 });

        caller.Contents.Set(device.Id, static _ => throw new InvalidOperationException("broken"));
        var work = await caller.TakeAsync(device.Id);
        work.Configuration.Should().BeNull();
        work.Command!.Id.Should().Be(command);
        caller.Contents.Set(device.Id, static _ => DeviceErrors.NotFound);
        (await caller.TakeAsync(device.Id)).Configuration.Should().BeNull();
        caller.Contents.Set(device.Id, new string('x', DeviceConfigurationLimits.MaxBytes));
        (await caller.TakeAsync(device.Id)).Configuration.Should().BeNull();
        caller.Contents.Set(device.Id, new string('x', DeviceConfigurationLimits.MaxBytes - 100));

        (await caller.TakeAsync(device.Id)).Configuration.Should().NotBeNull();
    }

    [Fact]
    public async Task FR013_FR014_FR016_FR022_CommandsRunOneAfterTheOther() {
        await using var caller = await CallerAsync();
        var device = await caller.ConfiguredAsync();
        var first = await caller.SendAsync(device.Id, new OpenValve { Percent = 40, Note = "ä" });
        var second = await caller.SendAsync(device.Id, new OpenValve { Percent = 0 });
        var sentAt = caller.Now;
        (await caller.StateAsync(first)).Should().Be(ClientCommandState.Waiting);

        var run = (await caller.TakeAsync(device.Id)).Command!;
        run.Id.Should().Be(first);
        run.Name.Should().Be("open");
        run.Arguments.GetProperty("percent").GetInt32().Should().Be(40);
        run.Arguments.GetProperty("note").GetString().Should().Be("ä");
        run.ExpiresAt.Should().Be(sentAt + TimeSpan.FromMinutes(2));
        run.RunsFor.Should().Be(TimeSpan.FromMinutes(10));
        (await caller.TakeAsync(device.Id)).Command!.Id.Should().Be(first, "it was not answered (FR-015)");
        (await caller.Commands.GetResultAsync<ValveOpened>(first, Ct)).Error.Code.Should().Be(DeviceErrorCodes.CommandOpen);

        caller.Time.Advance(TimeSpan.FromMinutes(1));
        await caller.ReportAsync(device.Id, Outcome(first, ClientCommandState.Running));
        var running = (await caller.Commands.FindAsync(first, Ct))!;
        running.State.Should().Be(ClientCommandState.Running);
        running.SentAt.Should().Be(sentAt);
        running.ExpiresAt.Should().Be(caller.Now + TimeSpan.FromMinutes(10));
        caller.Time.Advance(TimeSpan.FromMinutes(5));
        await caller.ReportAsync(device.Id, Outcome(first, ClientCommandState.Running));
        (await caller.Commands.FindAsync(first, Ct))!.ExpiresAt.Should().Be(running.ExpiresAt, "it is given its time once");

        await caller.ReportAsync(device.Id, Outcome(first, ClientCommandState.Succeeded, """{"percent":39}"""));
        var ended = (await caller.Commands.FindAsync(first, Ct))!;
        ended.State.Should().Be(ClientCommandState.Succeeded);
        ended.EndedAt.Should().Be(caller.Now);
        (await caller.Commands.GetResultAsync<ValveOpened>(first, Ct)).Value.Percent.Should().Be(39);
        await caller.ReportAsync(device.Id, Outcome(first, ClientCommandState.Failed, error: "late"));
        (await caller.StateAsync(first)).Should().Be(ClientCommandState.Succeeded, "it has ended");

        // The second one waited longer than it may.
        (await caller.TakeAsync(device.Id)).Command.Should().BeNull();
        (await caller.StateAsync(second)).Should().Be(ClientCommandState.Expired);
        (await caller.Commands.GetResultAsync<ValveOpened>(second, Ct)).IsSuccess.Should().BeFalse();
        (await caller.Commands.GetResultAsync<ValveOpened>(Guid.CreateVersion7(), Ct)).Error.Code
            .Should().Be(DeviceErrorCodes.CommandNotFound);
    }

    [Fact]
    public async Task FR011_FR023_ACommandThatCannotBeSent_IsRefused() {
        await using var caller = await CallerAsync();
        var device = await caller.ConfiguredAsync();
        var pending = await caller.CreateAsync(DeviceKindsUnderTest.Configured);
        var other = (await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id)).Device;

        (await CodeAsync("nobody")).Should().Be(DeviceErrorCodes.NotFound);
        (await CodeAsync(pending.Id)).Should().Be(DeviceErrorCodes.State);
        (await CodeAsync(other.Id)).Should().Be(DeviceErrorCodes.CommandUnsupported);
        await FluentActions.Awaiting(() => caller.SendAsync(device.Id, new OpenValve { Note = new string('x', 16 * 1024) }))
            .Should().ThrowAsync<ArgumentException>();
        foreach (var expires in new[] { TimeSpan.FromMilliseconds(999), TimeSpan.FromDays(30.1) })
            await FluentActions.Awaiting(() => caller.SendAsync(device.Id, new Blink(), expires))
                .Should().ThrowAsync<ArgumentOutOfRangeException>();
        for (var index = 0; index < ClientCommandLimits.MaxOpen; index++)
            await caller.SendAsync(device.Id, new OpenValve { Percent = index });

        (await CodeAsync(device.Id)).Should().Be(DeviceErrorCodes.CommandsFull);

        async Task<string?> CodeAsync(string deviceId) {
            var sent = await caller.Commands.SendAsync(deviceId, new OpenValve(), cancellationToken: Ct);
            return sent.IsSuccess ? null : sent.Error.Code;
        }
    }

    // A device is told whole seconds: it would drop a command with none left, and the application would hear of it late.
    [Fact]
    public async Task FR012_ACommandInItsLastSecond_IsNotSent() {
        await using var caller = await CallerAsync();
        var device = await caller.ConfiguredAsync();
        var late = await caller.SendAsync(device.Id, new OpenValve { Percent = 1 }, ClientCommandLimits.ShortestExpiry);
        caller.Time.Advance(ClientCommandLimits.ShortestExpiry - TimeSpan.FromMilliseconds(900));

        (await caller.TakeAsync(device.Id)).Command.Should().BeNull();

        (await caller.StateAsync(late)).Should().Be(ClientCommandState.Expired);
    }

    [Fact]
    public async Task FR012_ACommandThatWasSent_HasSecondsMoreForItsOutcome_ButIsNotSentAgain() {
        await using var caller = await CallerAsync();
        var device = await caller.ConfiguredAsync();
        var command = await caller.SendAsync(device.Id, new OpenValve(), TimeSpan.FromSeconds(30));
        (await caller.TakeAsync(device.Id)).Command!.Id.Should().Be(command);

        caller.Time.Advance(TimeSpan.FromSeconds(35));
        (await caller.TakeAsync(device.Id)).Command.Should().BeNull();
        (await caller.StateAsync(command)).Should().Be(ClientCommandState.Sent);
        await caller.ReportAsync(device.Id, Outcome(command, ClientCommandState.Failed, error: "stuck"));

        var ended = (await caller.Commands.FindAsync(command, Ct))!;
        ended.State.Should().Be(ClientCommandState.Failed);
        ended.Error.Should().Be("stuck");
    }

    [Fact]
    public async Task FR020_Replace_CancelsWhatStillWaits() {
        await using var caller = await CallerAsync();
        var device = await caller.ConfiguredAsync();
        var sent = await caller.SendAsync(device.Id, new Blink());
        await caller.TakeAsync(device.Id);
        var waiting = await caller.SendAsync(device.Id, new Blink());
        var otherName = await caller.SendAsync(device.Id, new OpenValve());

        var newest = await caller.SendAsync(device.Id, new Blink());

        (await caller.StateAsync(sent)).Should().Be(ClientCommandState.Sent);
        (await caller.StateAsync(waiting)).Should().Be(ClientCommandState.Cancelled);
        (await caller.StateAsync(otherName)).Should().Be(ClientCommandState.Waiting);
        (await caller.StateAsync(newest)).Should().Be(ClientCommandState.Waiting);
    }

    [Fact]
    public async Task FR020_Replace_MakesRoomForItself_AndCancelsNothingWhenThereIsNone() {
        await using var caller = await CallerAsync();
        var device = await caller.ConfiguredAsync();
        var waiting = await caller.SendAsync(device.Id, new Blink());
        for (var index = 1; index < ClientCommandLimits.MaxOpen; index++) await caller.SendAsync(device.Id, new OpenValve());

        var newest = await caller.SendAsync(device.Id, new Blink());

        (await caller.StateAsync(waiting)).Should().Be(ClientCommandState.Cancelled);
        await caller.Commands.CancelAsync(newest, Ct);
        await caller.SendAsync(device.Id, new OpenValve());
        (await caller.Commands.SendAsync(device.Id, new Blink(), cancellationToken: Ct)).Error.Code
            .Should().Be(DeviceErrorCodes.CommandsFull);
    }

    [Fact]
    public async Task FR021_OnlyAWaitingCommand_IsCancelled() {
        await using var caller = await CallerAsync();
        var device = await caller.ConfiguredAsync();
        var sent = await caller.SendAsync(device.Id, new OpenValve());
        await caller.TakeAsync(device.Id);
        var waiting = await caller.SendAsync(device.Id, new OpenValve());

        (await caller.Commands.CancelAsync(waiting, Ct)).Value.State.Should().Be(ClientCommandState.Cancelled);
        (await caller.Commands.CancelAsync(sent, Ct)).Error.Code.Should().Be(DeviceErrorCodes.CommandSent);
        (await caller.Commands.CancelAsync(Guid.CreateVersion7(), Ct)).Error.Code
            .Should().Be(DeviceErrorCodes.CommandNotFound);
    }

    [Fact]
    public async Task FR017_WhatADeviceSaysOfSomethingElse_ChangesNothing_AndNonsenseIsRefused() {
        await using var caller = await CallerAsync();
        var device = await caller.ConfiguredAsync();
        var neighbour = await caller.ConfiguredAsync();
        var command = await caller.SendAsync(device.Id, new OpenValve());

        await caller.ReportAsync(neighbour.Id, Outcome(command, ClientCommandState.Running));
        await caller.ReportAsync(neighbour.Id, Outcome(command, ClientCommandState.Succeeded));
        await caller.ReportAsync(device.Id, Outcome(Guid.CreateVersion7(), ClientCommandState.Failed));
        (await caller.StateAsync(command)).Should().Be(ClientCommandState.Waiting);

        DeviceReport[] refused = [
            Outcome(command, ClientCommandState.Waiting), Outcome(command, ClientCommandState.Cancelled),
            Outcome(command, ClientCommandState.Failed, error: new string('x', 501)),
            Outcome(command, ClientCommandState.Succeeded, $"\"{new string('x', 16 * 1024)}\""),
            new() { Configuration = new() { Applied = -1 } }, new() { Configuration = new() { Failed = 0 } },
            new() { Configuration = new() { Failed = 1, Error = new string('x', 501) } }
        ];
        foreach (var report in refused)
            (await caller.Devices.ReportAsync(device.Id, report, Ct)).Error.Code.Should().Be(DeviceErrorCodes.ReportInvalid);
        (await caller.StateAsync(command)).Should().Be(ClientCommandState.Waiting);
    }

    [Fact]
    public async Task FR022_CommandsAreReadInPages_TheNewestFirst() {
        await using var caller = await CallerAsync();
        var device = await caller.ConfiguredAsync();
        var sent = new List<Guid>();
        for (var index = 0; index < 5; index++) sent.Add(await caller.SendAsync(device.Id, new OpenValve()));

        var pages = new List<IReadOnlyList<Guid>>();
        long? before = null;
        do {
            var page = await caller.Commands.ListAsync(device.Id, new ClientCommandQuery { Limit = 2, Before = before }, Ct);
            pages.Add([.. page.Items.Select(static command => command.Id)]);
            before = page.Next;
        } while (before is not null);

        pages.Select(static page => page.Count).Should().Equal(2, 2, 1);
        pages.SelectMany(static page => page).Should().Equal(Enumerable.Reverse(sent));
        (await caller.Commands.ListAsync("nobody", cancellationToken: Ct)).Items.Should().BeEmpty();
    }

    [Fact]
    public async Task ACallerInATenant_ReachesTheWorkOfItsDevicesOnly() {
        await using var acme = await CallerAsync("acme");
        await using var other = new DeviceCaller(acme.Services.GetRequiredService<IServiceScopeFactory>()
            .CreateScope().ServiceProvider, "other");
        var device = await acme.ConfiguredAsync();
        var command = await acme.SendAsync(device.Id, new OpenValve());

        (await other.Commands.FindAsync(command, Ct)).Should().BeNull();
        (await other.Commands.CancelAsync(command, Ct)).Error.Code.Should().Be(DeviceErrorCodes.CommandNotFound);
        (await other.Commands.ListAsync(device.Id, cancellationToken: Ct)).Items.Should().BeEmpty();
        (await other.Commands.SendAsync(device.Id, new OpenValve(), cancellationToken: Ct)).Error.Code
            .Should().Be(DeviceErrorCodes.NotFound);
        (await other.Configurations.FindAsync(device.Id, Ct)).Should().BeNull();
        (await other.Configurations.ChangedAsync(device.Id, Ct)).Error.Code.Should().Be(DeviceErrorCodes.NotFound);
        (await other.Devices.TakeOpenWorkAsync(device.Id, cancellationToken: Ct)).Error.Code
            .Should().Be(DeviceErrorCodes.NotFound);
        (await acme.StateAsync(command)).Should().Be(ClientCommandState.Waiting);
    }

    [Fact]
    public async Task ADeviceThatIsBlocked_IsGivenNothing() {
        await using var caller = await CallerAsync();
        var device = await caller.ConfiguredAsync();
        await caller.Devices.BlockAsync(device.Id, Ct);

        (await caller.Devices.TakeOpenWorkAsync(device.Id, cancellationToken: Ct)).Error.Code.Should().Be(DeviceErrorCodes.State);
    }

    // FR-019 and FR-022: nobody has to ask for the command.
    [Fact]
    public async Task ARound_EndsWhatIsOverdue_AndForgetsWhatIsOld() {
        await using var caller = await CallerAsync();
        await using var node = await LinkNode.StartAsync(caller.Services);
        var device = await caller.ConfiguredAsync();
        var sent = await caller.SendAsync(device.Id, new OpenValve(), TimeSpan.FromSeconds(30));
        await caller.TakeAsync(device.Id);
        var waiting = await caller.SendAsync(device.Id, new OpenValve(), TimeSpan.FromSeconds(30));

        caller.Time.Advance(TimeSpan.FromSeconds(30));
        await node.RoundAsync();
        // The clock starts a round of the node's own as well. This one passes over the rows that one is ending.
        await Eventually(async () => await caller.StateAsync(waiting) == ClientCommandState.Expired);
        (await caller.StateAsync(sent)).Should().Be(ClientCommandState.Sent, "its outcome may be on its way");
        caller.Time.Advance(TimeSpan.FromSeconds(30));
        await node.RoundAsync();
        await Eventually(async () => await caller.StateAsync(sent) == ClientCommandState.Expired);

        caller.Time.Advance(caller.Services.GetRequiredService<DeviceOptions>().HistoryRetention + TimeSpan.FromHours(1));
        await node.RoundAsync();
        await Eventually(async () => await caller.Commands.FindAsync(sent, Ct) is null);
        (await caller.Commands.FindAsync(waiting, Ct)).Should().BeNull();
    }

    [Fact]
    public async Task ALink_IsSentWhatIsOpen_OnceTheDeviceSaidHello_AndThenEachChange() {
        await using var caller = await CallerAsync();
        await using var node = await LinkNode.StartAsync(caller.Services);
        var device = await caller.ConfiguredAsync();
        var first = await caller.SendAsync(device.Id, new OpenValve { Percent = 1 });
        var target = new RecordingTarget();
        await using var link = await node.Links.OpenAsync(IdentityOf(device), target, Ct);
        await node.RoundAsync();
        target.Sent.Should().BeEmpty("the device did not say hello");

        link.Start(null);
        await Eventually(() => target.Versions.SequenceEqual([1]) && target.Commands.SequenceEqual([first]));

        var second = await caller.SendAsync(device.Id, new OpenValve { Percent = 2 });
        await caller.ReportAsync(device.Id, new DeviceReport {
            Link = link.Number, Configuration = new() { Applied = 1 }, Command = new() { Id = first, State = ClientCommandState.Succeeded }
        });
        await Eventually(() => target.Commands.SequenceEqual([first, second]));
        await caller.Configurations.ChangedAsync(device.Id, Ct);
        await Eventually(() => target.Versions.SequenceEqual([1, 2]));
        await caller.ReportAsync(device.Id, new DeviceReport {
            Link = link.Number, Configuration = new() { Failed = 2, Error = "no" }
        });
        await node.RoundAsync();
        target.Versions.Should().Equal([1, 2], "a version that failed is not sent again (FR-007)");
        target.Commands.Should().Equal(first, second);
    }

    [Fact]
    public async Task FR015_FR032_ANewLink_EndsTheOlder_AndIsSentTheSameCommand() {
        await using var caller = await CallerAsync();
        await using var node = await LinkNode.StartAsync(caller.Services);
        var device = await caller.ConfiguredAsync();
        var command = await caller.SendAsync(device.Id, new OpenValve());
        var older = new RecordingTarget();
        var newer = new RecordingTarget();
        await using var first = await node.Links.OpenAsync(IdentityOf(device), older, Ct);
        first.Start(1);
        await Eventually(() => older.Commands.Count == 1);

        await using var second = await node.Links.OpenAsync(IdentityOf(device), newer, Ct);
        second.Start(1);

        second.Number.Should().BeGreaterThan(first.Number);
        await Eventually(() => older.Replaced && newer.Commands.SequenceEqual([command]));
        newer.Versions.Should().BeEmpty("it has version 1");
        (await caller.Devices.ReportAsync(device.Id,
                Outcome(command, ClientCommandState.Failed) with { Link = first.Number, SoftwareVersion = "old" }, Ct))
            .Error.Code.Should().Be(DeviceErrorCodes.LinkReplaced);
        (await caller.StateAsync(command)).Should().Be(ClientCommandState.Sent);
        (await caller.Devices.FindAsync(device.Id, Ct))!.SoftwareVersion.Should().BeNull();
        await caller.ReportAsync(device.Id, Outcome(command, ClientCommandState.Failed) with { Link = second.Number });
    }

    [Fact]
    public async Task FR008_ALink_AsksASourceThatFailedAgain() {
        await using var caller = await CallerAsync();
        await using var node = await LinkNode.StartAsync(caller.Services);
        var device = await caller.ConfiguredAsync();
        var asked = 0;
        caller.Contents.Set(device.Id, _ => {
            Interlocked.Increment(ref asked);
            throw new InvalidOperationException("broken");
        });
        var target = new RecordingTarget();
        await using var link = await node.Links.OpenAsync(IdentityOf(device), target, Ct);
        link.Start(null);
        await Eventually(() => Volatile.Read(ref asked) > 0);

        caller.Contents.Set(device.Id, "again");

        await Eventually(() => {
            caller.Time.Advance(TimeSpan.FromSeconds(10));
            return target.Versions.Contains(1);
        });
    }

    internal static DeviceReport Outcome(Guid id, ClientCommandState state, string? result = null, string? error = null) {
        return new DeviceReport {
            Command = new ClientCommandReport {
                Id = id, State = state, Result = result is null ? null : JsonElement.Parse(result), Error = error
            }
        };
    }

    internal static DeviceIdentity IdentityOf(Device device) {
        return new DeviceIdentity {
            Id = device.Id, Kind = device.Kind, Name = device.Name, TenantId = device.TenantId, Generation = 1
        };
    }

    internal static Task Eventually(Func<bool> condition) {
        return Eventually(() => Task.FromResult(condition()));
    }

    internal static async Task Eventually(Func<Task<bool>> condition) {
        for (var end = DateTime.UtcNow.AddSeconds(20); !await condition();) {
            DateTime.UtcNow.Should().BeBefore(end, "it should have happened by now");
            await Task.Delay(10, Ct);
        }
    }
}

/// <summary>What the tests of open work ask a caller for.</summary>
internal static class DeviceOpenWorkCalls {
    extension(DeviceCaller caller) {
        public IDeviceConfigurations Configurations => caller.Services.GetRequiredService<IDeviceConfigurations>();

        public IDeviceCommands Commands => caller.Services.GetRequiredService<IDeviceCommands>();

        public ValveContents Contents => caller.Services.GetRequiredService<ValveContents>();

        /// <summary>An active device of <see cref="DeviceKindsUnderTest.Configured"/>.</summary>
        public async Task<Device> ConfiguredAsync() {
            return (await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Configured)).Id)).Device;
        }

        public async Task<DeviceOpenWork> TakeAsync(string deviceId, bool started = false) {
            return (await caller.Devices.TakeOpenWorkAsync(deviceId, started, TestContext.Current.CancellationToken)).Value;
        }

        public async Task ReportAsync(string deviceId, DeviceReport report) {
            (await caller.Devices.ReportAsync(deviceId, report, TestContext.Current.CancellationToken)).IsSuccess
                .Should().BeTrue();
        }

        public async Task<Guid> SendAsync(string deviceId, IDeviceCommand command, TimeSpan? expires = null) {
            return (await caller.Commands.SendAsync(deviceId, command, new DeviceCommandOptions { Expires = expires },
                TestContext.Current.CancellationToken)).Value;
        }

        public async Task<ClientCommandState> StateAsync(Guid command) {
            return (await caller.Commands.FindAsync(command, TestContext.Current.CancellationToken))!.State;
        }
    }
}

/// <summary>The running links of one node.</summary>
internal sealed class LinkNode(DeviceLinks links, QueueWorker? queue) : IAsyncDisposable {
    public DeviceLinks Links => links;

    public static async Task<LinkNode> StartAsync(IServiceProvider services) {
        var ct = TestContext.Current.CancellationToken;
        var links = services.GetRequiredService<DeviceLinks>();
        if (services.GetService<ISqlHints>() is { } hints) {
            var listening = new TaskCompletionSource();
            await using var probe = hints.Listen(DeviceLinks.Channel, new Probe(listening));
            await links.StartAsync(ct);
            await listening.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        else await links.StartAsync(ct);

        return new LinkNode(links, services.GetService<QueueWorker>());
    }

    /// <summary>One round now, apart from those the clock starts, after the queue's own, which ends what is over.</summary>
    public async Task RoundAsync() {
        if (queue is not null) await queue.EndOverAsync();
        await links.RunOnceAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync() {
        await links.StopAsync(CancellationToken.None);
    }

    private sealed class Probe(TaskCompletionSource listening) : ISqlHintListener {
        public void Received(string name) {
        }

        public void Listening() {
            listening.TrySetResult();
        }
    }
}

/// <summary>Remembers what a link was sent.</summary>
internal sealed class RecordingTarget : IDeviceLinkTarget {
    private readonly ConcurrentQueue<DeviceOpenWork> _sent = new();

    public IReadOnlyList<DeviceOpenWork> Sent => [.. _sent];

    public IReadOnlyList<long> Versions =>
        [.. _sent.Where(static work => work.Configuration is not null).Select(static work => work.Configuration!.Version)];

    public IReadOnlyList<Guid> Commands =>
        [.. _sent.Where(static work => work.Command is not null).Select(static work => work.Command!.Id)];

    public volatile bool Replaced;

    public ValueTask SendAsync(DeviceOpenWork work, CancellationToken cancellationToken) {
        _sent.Enqueue(work);
        return ValueTask.CompletedTask;
    }

    public ValueTask ReplacedAsync(CancellationToken cancellationToken) {
        Replaced = true;
        return ValueTask.CompletedTask;
    }
}

/// <summary>The contract in memory.</summary>
public sealed class InMemoryDeviceOpenWorkTests : DeviceOpenWorkContractTests, IAsyncDisposable {
    private readonly ServiceProvider _services = DeviceKindsUnderTest.Add(new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(DeviceClock.Create())
            .AddSingleton<ITenantResolver, NoTenantResolver>()
            .AddElarionTenantScoping()
            .AddElarionInMemoryDevices())
        .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

    protected override Task<IServiceProvider> ServicesAsync() {
        return Task.FromResult<IServiceProvider>(_services);
    }

    public ValueTask DisposeAsync() {
        return _services.DisposeAsync();
    }
}

/// <summary>The contract on PostgreSQL, each test on a node of its own.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlDeviceOpenWorkTests(PostgreSqlDevicesFixture fixture)
    : DeviceOpenWorkContractTests, IClassFixture<PostgreSqlDevicesFixture>, IAsyncDisposable {
    private StoreTestHost? _node;

    protected override async Task<IServiceProvider> ServicesAsync() {
        _node = fixture.CreatePeer(await fixture.GetHostAsync(StoreHost.Sql), static _ => { });
        return _node.Services;
    }

    public async ValueTask DisposeAsync() {
        if (_node is not null) await _node.DisposeAsync();
    }
}
