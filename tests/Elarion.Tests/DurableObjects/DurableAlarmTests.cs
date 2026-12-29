using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Queues;
using Elarion.Sql;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.DurableObjects;

/// <summary>
/// The alarm of a durable object (spec 0074, FR-022 to FR-026, FR-031) on PostgreSQL: one message per object,
/// which a set alarm makes wait, whose run locks the object and compares, and which the test support runs with the test's clock. Skips when
/// Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DurableAlarmTests(PostgreSqlJobStoreFixture fixture)
    : DurableObjectTestBase(fixture), IClassFixture<PostgreSqlJobStoreFixture> {
    [Fact]
    public async Task Spec0074_FR024_FR031_ADueAlarm_CallsTheObjectInItsTenantWithoutAUser_AndTheTestSupportRunsIt() {
        var host = await ObjectHostAsync();
        var key = Guid.NewGuid();
        await OnScopeAsync(host, scope => PairingOf(scope, key).StartAsync("1234", TimeSpan.FromMinutes(10), Ct).AsTask());

        (await DrainAsync(host)).Should().BeEmpty("the alarm is not due yet");
        Clock.Advance(TimeSpan.FromMinutes(10));
        var reports = await DrainAsync(host);

        reports.Should().ContainSingle().Which.Error.Should().BeNull();
        var call = Probe(host).Calls.Should().ContainSingle().Subject;
        call.Key.Should().Be(key);
        call.AlarmAt.Should().BeNull("the alarm is emptied as it runs");
        call.State!.Code.Should().Be("1234");
        (await RowsAsync(host, Pairing.Name, key.ToString())).Should().Be(0, "the alarm cleared the object, without a worker");
    }

    [Fact]
    public async Task Spec0161_FR016_AnAlarmOfAnObjectWhoseStateABuildCannotRead_WaitsWithoutAnAttempt_ForANodeThatCan() {
        var host = await ObjectHostAsync();
        var key = Guid.NewGuid();
        await OnScopeAsync(host, scope => PairingOf(scope, key).StartAsync("1234", TimeSpan.FromMinutes(10), Ct).AsTask());
        var readable = await StateTextAsync(host, Pairing.Name, key.ToString());
        // As a node of a newer build left it: this one does not know the shape.
        await WriteStateAsync("""{"Code":["1234"]}""");
        Clock.Advance(TimeSpan.FromMinutes(10));

        (await DrainAsync(host)).Should().ContainSingle().Which.Error!.Code.Should().Be(QueueErrors.Unreadable);

        Probe(host).Calls.Should().BeEmpty();
        (await host.ValueAsync<int>(
                $"SELECT attempt FROM elarion_queue_messages WHERE name = {Pairing.Name + ".alarm"} AND state = {"waiting"}"))
            .Should().Be(0, "no attempt is used up");
        (await AlarmAtRowAsync()).Should().NotBeNull("the alarm did not run");

        await WriteStateAsync(readable);
        Clock.Advance(TimeSpan.FromSeconds(5));
        (await DrainAsync(host)).Should().ContainSingle().Which.Error.Should().BeNull();
        Probe(host).Calls.Should().ContainSingle().Which.State!.Code.Should().Be("1234");
        return;

        Task<int> WriteStateAsync(string state) => host.ExecuteAsync(
            $"UPDATE elarion_durable_objects SET state = {state}::json WHERE name = {Pairing.Name} AND key = {key.ToString()}");

        Task<DateTimeOffset?> AlarmAtRowAsync() => host.ValueAsync<DateTimeOffset?>(
            $"SELECT alarm_on_utc FROM elarion_durable_objects WHERE name = {Pairing.Name} AND key = {key.ToString()}");
    }

    [Fact]
    public async Task Spec0074_FR022_FR025_AnAlarmMovedLater_DoesNotRunForTheOldTime() {
        var host = await ObjectHostAsync();
        var key = Guid.NewGuid();
        await OnScopeAsync(host, scope => PairingOf(scope, key).StartAsync("1234", TimeSpan.FromMinutes(10), Ct).AsTask());
        await SetAlarmAsync(host, key, Start.AddMinutes(20));

        Clock.Advance(TimeSpan.FromMinutes(10));
        (await DrainAsync(host)).Should().ContainSingle().Which.Error.Should().BeNull();

        Probe(host).Calls.Should().BeEmpty("the message found the alarm moved and waits for the new time");
        (await host.ValueAsync<DateTimeOffset>(
                $"SELECT due_on_utc FROM elarion_queue_messages WHERE name = {Pairing.Name + ".alarm"} AND state = {"waiting"}"))
            .Should().Be(Start.AddMinutes(20));
        (await AlarmAtAsync(host, key)).Should().Be(Start.AddMinutes(20));

        Clock.Advance(TimeSpan.FromMinutes(10));
        await DrainAsync(host);

        Probe(host).Calls.Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0074_FR022_AnAlarmMovedOnEveryEvent_RunsOnce_AfterTheLastOne() {
        var host = await ObjectHostAsync();
        var key = Guid.NewGuid();
        for (var i = 0; i < 5; i++) {
            await SetAlarmAsync(host, key, Clock.GetUtcNow().AddMinutes(1));
            Clock.Advance(TimeSpan.FromSeconds(30));
            await DrainAsync(host);
        }

        Probe(host).Calls.Should().BeEmpty();
        Clock.Advance(TimeSpan.FromMinutes(1));
        await DrainAsync(host);
        await DrainAsync(host);

        Probe(host).Calls.Should().ContainSingle();
        (await AlarmMessagesAsync(host, Pairing.Name)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0074_FR022_AnAlarmSetLaterOnEveryCall_LeavesItsWaitingMessageUnwritten() {
        var host = await ObjectHostAsync();
        var key = Guid.NewGuid();
        await SetAlarmAsync(host, key, Start.AddMinutes(10));
        var version = await WaitingVersionAsync(host);

        for (var i = 1; i <= 3; i++) await SetAlarmAsync(host, key, Start.AddMinutes(10 + i));

        (await WaitingVersionAsync(host)).Should()
            .Be(version, "a message that already waits early enough is not written again (ADR-0231, point 4)");
        (await WaitingDueAsync(host)).Should().Be(Start.AddMinutes(10), "the message waits for the earliest time");
        (await AlarmAtAsync(host, key)).Should().Be(Start.AddMinutes(13));
    }

    [Fact]
    public async Task Spec0074_FR022_AnAlarmSetEarlier_ReplacesItsWaitingMessage() {
        var host = await ObjectHostAsync();
        var key = Guid.NewGuid();
        await SetAlarmAsync(host, key, Start.AddMinutes(10));
        var version = await WaitingVersionAsync(host);

        await SetAlarmAsync(host, key, Start.AddMinutes(5));

        (await WaitingVersionAsync(host)).Should().NotBe(version);
        (await WaitingDueAsync(host)).Should().Be(Start.AddMinutes(5));
        (await AlarmMessagesAsync(host, Pairing.Name)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0074_FR022_AClearedAlarm_DoesNotRun() {
        var host = await ObjectHostAsync();
        var key = Guid.NewGuid();
        await OnScopeAsync(host, scope => PairingOf(scope, key).StartAsync("1234", TimeSpan.FromMinutes(10), Ct).AsTask());
        await OnScopeAsync(host, scope => PairingOf(scope, key).RunAsync(static call => {
            call.Self.ClearAlarm();
            return ValueTask.FromResult(Result.Success());
        }, Ct).AsTask());

        (await AlarmAtAsync(host, key)).Should().BeNull();
        Clock.Advance(TimeSpan.FromMinutes(10));
        (await DrainAsync(host)).Should().ContainSingle().Which.Error.Should().BeNull();

        Probe(host).Calls.Should().BeEmpty();
        (await RowsAsync(host, Pairing.Name, key.ToString())).Should().Be(1, "the state stays; only the alarm is gone");
    }

    [Theory]
    [InlineData("move")]
    [InlineData("clear")]
    [InlineData("keep")]
    public async Task Spec0074_FR025_AChangeOfTheAlarm_BetweenTheClaimOfItsMessageAndItsLock_IsWhatTheRunSees(string change) {
        var host = await ObjectHostAsync();
        var key = Guid.NewGuid();
        await OnScopeAsync(host, scope => PairingOf(scope, key).StartAsync("1234", TimeSpan.FromMinutes(10), Ct).AsTask());
        Clock.Advance(TimeSpan.FromMinutes(10));

        // A command holds the object while the message is claimed, so the run waits for the object's lock; then the command
        // changes the alarm, and commits.
        await using var scope = host.CreateScope();
        var transaction = await scope.UnitOfWork.BeginAsync(default, Ct);
        await PairingOf(scope, key).RunAsync(static _ => ValueTask.FromResult(Result.Success()), Ct);
        var drain = DrainAsync(host);
        await Wait.UntilAsync(async () => await AlarmMessagesAsync(host, Pairing.Name, "running") == 1);
        await PairingOf(scope, key).RunAsync(call => {
            if (change == "move") call.Self.SetAlarm(Start.AddMinutes(30));
            else if (change == "clear") call.Self.ClearAlarm();
            return ValueTask.FromResult(Result.Success());
        }, Ct);
        await transaction.CommitAsync(Ct);
        await transaction.DisposeAsync();
        await drain;

        if (change == "keep") {
            Probe(host).Calls.Should().ContainSingle("the alarm is still due when the run gets the object");
            return;
        }

        Probe(host).Calls.Should().BeEmpty("the run compares the alarm under the lock");
        (await AlarmMessagesAsync(host, Pairing.Name)).Should().Be(change == "move" ? 1 : 0);
        (await AlarmAtAsync(host, key)).Should().Be(change == "move" ? Start.AddMinutes(30) : null);
    }

    [Fact]
    public async Task Spec0074_FR026_AnAlarmThatFailsBeforeItsCommit_RunsAgain_AndItsChangeIsThereOnce() {
        var host = await ObjectHostAsync();
        var key = Guid.NewGuid();
        var probe = Probe(host);
        var attempts = 0;
        probe.Behavior = call => {
            call.Self.State = call.Self.State! with { WrongAttempts = call.Self.State.WrongAttempts + 1 };
            if (Interlocked.Increment(ref attempts) == 1) throw new InvalidOperationException("The process died here.");
            return ValueTask.FromResult(Result.Success());
        };
        await OnScopeAsync(host, scope => PairingOf(scope, key).StartAsync("1234", TimeSpan.FromMinutes(10), Ct).AsTask());

        Clock.Advance(TimeSpan.FromMinutes(10));
        (await DrainAsync(host)).Should().ContainSingle().Which.Error.Should().NotBeNull();
        (await AlarmAtAsync(host, key)).Should().Be(Start.AddMinutes(10), "the failed run changed nothing, and the message waits");
        Clock.Advance(TimeSpan.FromHours(2));
        (await DrainAsync(host)).Should().ContainSingle().Which.Error.Should().BeNull();
        Clock.Advance(TimeSpan.FromHours(2));
        (await DrainAsync(host)).Should().BeEmpty("a run that committed is done: the alarm ran once");

        probe.Calls.Should().HaveCount(2);
        (await StateTextAsync(host, Pairing.Name, key.ToString())).Should().Contain("\"wrongAttempts\":1");
        (await AlarmAtAsync(host, key)).Should().BeNull();
    }

    [Fact]
    public async Task Spec0074_FR023_FR026_AnAlarmThatFailsForGood_IsADeadMessage_AlarmAtIsEmpty_AndAnOperatorRunsItAgain() {
        var host = await ObjectHostAsync();
        var key = Guid.NewGuid();
        var probe = Probe(host);
        probe.Behavior = static _ => ValueTask.FromResult<Result>(AppError.Internal("The alarm broke."));
        await OnScopeAsync(host, scope => PairingOf(scope, key).StartAsync("1234", TimeSpan.FromMinutes(10), Ct).AsTask());
        // A message is tried ten times; the alarm is at its last attempt.
        await host.ExecuteAsync($"UPDATE elarion_queue_messages SET attempt = 9 WHERE name = {Pairing.Name + ".alarm"}");

        Clock.Advance(TimeSpan.FromMinutes(10));
        await DrainAsync(host);

        var id = await host.ValueAsync<Guid>(
            $"SELECT id FROM elarion_queue_messages WHERE name = {Pairing.Name + ".alarm"} AND state = {"dead"}");
        (await AlarmAtAsync(host, key)).Should().BeNull("an alarm that failed for good will not run");

        probe.Behavior = null;
        (await OnScopeAsync(host, scope => scope.Get<IQueueStore>().RetryAsync(id, Ct).AsTask()))
            .Should().Be(MessageChange.Made);
        (await AlarmAtAsync(host, key)).Should().Be(Start.AddMinutes(10), "the operator's retry makes the alarm run again");
        await DrainAsync(host);

        probe.Calls.Should().HaveCount(2);
        (await RowsAsync(host, Pairing.Name, key.ToString())).Should().Be(0);
    }

    [Fact]
    public async Task Spec0074_FR023_FR026_AnObjectWithoutState_KeepsTheTimeOfAnAlarmThatFailedForGood_ForAnOperatorsRetry() {
        var host = await ObjectHostAsync();
        var key = Guid.NewGuid();
        var probe = Probe(host);
        probe.Behavior = static _ => ValueTask.FromResult<Result>(AppError.Internal("The alarm broke."));
        var at = Start.AddMinutes(10);
        await OnScopeAsync(host, scope => PairingOf(scope, key).RunAsync(call => {
            call.Self.SetAlarm(at);
            return ValueTask.FromResult(Result.Success());
        }, Ct).AsTask());
        await host.ExecuteAsync($"UPDATE elarion_queue_messages SET attempt = 9 WHERE name = {Pairing.Name + ".alarm"}");
        Clock.Advance(TimeSpan.FromMinutes(10));
        await DrainAsync(host);
        var id = await host.ValueAsync<Guid>(
            $"SELECT id FROM elarion_queue_messages WHERE name = {Pairing.Name + ".alarm"} AND state = {"dead"}");

        // A call that leaves the state empty and does not touch the alarm.
        (await OnScopeAsync(host, scope => PairingOf(scope, key).RunAsync(
                static _ => ValueTask.FromResult(Result.Success()), Ct).AsTask()))
            .IsSuccess.Should().BeTrue();

        (await RowsAsync(host, Pairing.Name, key.ToString())).Should()
            .Be(1, "the time of an alarm whose message is dead stays for an operator's retry");
        (await AlarmAtAsync(host, key)).Should().BeNull("an alarm that failed for good will not run");

        probe.Behavior = null;
        (await OnScopeAsync(host, scope => scope.Get<IQueueStore>().RetryAsync(id, Ct).AsTask()))
            .Should().Be(MessageChange.Made);
        await DrainAsync(host);

        probe.Calls.Should().HaveCount(2, "the operator's retry runs the alarm");
        probe.Calls.Last().State.Should().BeNull();
        (await RowsAsync(host, Pairing.Name, key.ToString())).Should().Be(0, "the alarm ran and the object is empty");
    }

    [Fact]
    public async Task Spec0074_FR023_FR026_AfterAFinalFailureOrACancel_ANewAlarmRuns_WithFreshAttempts() {
        var host = await ObjectHostAsync();
        var key = Guid.NewGuid();
        await OnScopeAsync(host, scope => PairingOf(scope, key).StartAsync("1234", TimeSpan.FromMinutes(10), Ct).AsTask());
        var id = await host.ValueAsync<Guid>($"SELECT id FROM elarion_queue_messages WHERE name = {Pairing.Name + ".alarm"}");

        (await OnScopeAsync(host, scope => scope.Get<IQueueStore>().CancelAsync(id, Ct).AsTask()))
            .Should().Be(MessageChange.Made);
        (await AlarmAtAsync(host, key)).Should().BeNull("an operator cancelled the alarm");

        await OnScopeAsync(host, scope => PairingOf(scope, key).StartAsync("5678", TimeSpan.FromMinutes(20), Ct).AsTask());

        (await host.ValueAsync<int>(
                $"SELECT attempt FROM elarion_queue_messages WHERE name = {Pairing.Name + ".alarm"} AND state = {"waiting"}"))
            .Should().Be(0);
        Clock.Advance(TimeSpan.FromMinutes(20));
        await DrainAsync(host);
        Probe(host).Calls.Should().ContainSingle().Which.State!.Code.Should().Be("5678");
    }

    [Fact]
    public async Task Spec0074_FR026_ANewAlarm_TakesThePlaceOfOneThatWaitsForItsRetry_WithAllAttempts() {
        var host = await ObjectHostAsync();
        var key = Guid.NewGuid();
        var probe = Probe(host);
        probe.Behavior = static _ => ValueTask.FromResult<Result>(AppError.Internal("Not yet."));
        await OnScopeAsync(host, scope => PairingOf(scope, key).StartAsync("1234", TimeSpan.FromMinutes(10), Ct).AsTask());
        Clock.Advance(TimeSpan.FromMinutes(10));
        await DrainAsync(host);
        (await host.ValueAsync<int>(
                $"SELECT attempt FROM elarion_queue_messages WHERE name = {Pairing.Name + ".alarm"} AND state = {"waiting"}"))
            .Should().Be(1);

        await SetAlarmAsync(host, key, Clock.GetUtcNow().AddHours(3));

        (await host.ValueAsync<int>(
                $"SELECT attempt FROM elarion_queue_messages WHERE name = {Pairing.Name + ".alarm"} AND state = {"waiting"}"))
            .Should().Be(0, "a set alarm is a new alarm, with fresh attempts");
    }

    [Fact]
    public async Task Spec0074_FR024_AnAlarm_MaySetTheNextOne() {
        var host = await ObjectHostAsync();
        var key = Guid.NewGuid();
        var probe = Probe(host);
        probe.Behavior = call => {
            call.Self.SetAlarm(Clock.GetUtcNow().AddHours(1));
            return ValueTask.FromResult(Result.Success());
        };
        await OnScopeAsync(host, scope => PairingOf(scope, key).StartAsync("1234", TimeSpan.FromMinutes(10), Ct).AsTask());

        Clock.Advance(TimeSpan.FromMinutes(10));
        await DrainAsync(host);
        (await AlarmAtAsync(host, key)).Should().Be(Start.AddMinutes(70));
        Clock.Advance(TimeSpan.FromHours(1));
        await DrainAsync(host);

        probe.Calls.Should().HaveCount(2);
        (await AlarmAtAsync(host, key)).Should().Be(Start.AddMinutes(130));
    }

    [Fact]
    public async Task Spec0074_FR005_FR024_EqualKeysInTwoTenants_HaveAnAlarmEach_ThatRunsInItsTenant() {
        var host = await ObjectHostAsync(tenants: true);
        var key = Guid.NewGuid();
        await OnScopeAsync(host, scope => PairingOf(scope, key).StartAsync("a", TimeSpan.FromMinutes(10), Ct).AsTask(),
            tenant: "acme");
        await OnScopeAsync(host, scope => PairingOf(scope, key).StartAsync("g", TimeSpan.FromMinutes(10), Ct).AsTask(),
            tenant: "globex");

        (await AlarmMessagesAsync(host, Pairing.Name)).Should().Be(2);
        Clock.Advance(TimeSpan.FromMinutes(10));
        await DrainAsync(host);

        Probe(host).Calls.Select(static call => (call.Tenant, call.State!.Code)).Should()
            .BeEquivalentTo([("acme", "a"), ("globex", "g")]);
    }

    private static AlarmProbe Probe(JobTestHost host) {
        return host.Services.GetRequiredService<AlarmProbe>();
    }

    private static Task<Result> SetAlarmAsync(JobTestHost host, Guid key, DateTimeOffset at) {
        return OnScopeAsync(host, scope => PairingOf(scope, key).RunAsync(call => {
            call.Self.State ??= new Pending("0000", at, 0);
            call.Self.SetAlarm(at);
            return ValueTask.FromResult(Result.Success());
        }, Ct).AsTask());
    }

    // The row version of the alarm's waiting message: xmin changes with every write of the row.
    private static Task<string> WaitingVersionAsync(JobTestHost host) {
        return host.ValueAsync<string>(
            $"SELECT xmin::text FROM elarion_queue_messages WHERE name = {Pairing.Name + ".alarm"} AND state = {"waiting"}");
    }

    private static Task<DateTimeOffset> WaitingDueAsync(JobTestHost host) {
        return host.ValueAsync<DateTimeOffset>(
            $"SELECT due_on_utc FROM elarion_queue_messages WHERE name = {Pairing.Name + ".alarm"} AND state = {"waiting"}");
    }

    private static async Task<DateTimeOffset?> AlarmAtAsync(JobTestHost host, Guid key) {
        return (await OnScopeAsync(host, scope => PairingOf(scope, key).AlarmAtAsync(Ct).AsTask())).Value;
    }
}
