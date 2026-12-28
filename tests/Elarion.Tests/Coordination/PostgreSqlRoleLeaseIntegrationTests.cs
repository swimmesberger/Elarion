using AwesomeAssertions;
using Elarion.Coordination.PostgreSql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Coordination;

/// <summary>
/// The ADR-0049 role lease protocol against real PostgreSQL, driven deterministically: the lease
/// methods take their clock from a shared <see cref="FakeTimeProvider"/> (the database clock is
/// never consulted), so acquisition, blocking, expiry takeover, and release are all exact. The lease is written
/// once against the SQL session (ADR-0145), so every scenario runs in a host with EF Core and in one without it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlRoleLeaseIntegrationTests(PostgreSqlRoleLeaseFixture fixture)
    : IClassFixture<PostgreSqlRoleLeaseFixture> {
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Acquire_Renew_Block_TakeoverAfterExpiry(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var time = new FakeTimeProvider();
        var role = NewRole();
        var first = CreateLease(host, time, role, "instance-a");
        var second = CreateLease(host, time, role, "instance-b");

        // A acquires; B is blocked while the hold is fresh and learns who holds it.
        (await first.TryAcquireOrRenewAsync(TestToken)).Should().BeTrue();
        first.IsHeld.Should().BeTrue();
        (await second.TryAcquireOrRenewAsync(TestToken)).Should().BeFalse();
        second.IsHeld.Should().BeFalse();
        second.CurrentHolder.Should().Be("instance-a");

        // A renews mid-hold; B stays blocked.
        time.Advance(TimeSpan.FromSeconds(10));
        (await first.TryAcquireOrRenewAsync(TestToken)).Should().BeTrue();
        (await second.TryAcquireOrRenewAsync(TestToken)).Should().BeFalse();

        // A stops renewing: IsHeld decays locally at the safety margin, and once the stored hold
        // expires B takes over. A's next renewal attempt observes the loss.
        time.Advance(TimeSpan.FromSeconds(31));
        first.IsHeld.Should().BeFalse();
        (await second.TryAcquireOrRenewAsync(TestToken)).Should().BeTrue();
        second.IsHeld.Should().BeTrue();
        (await first.TryAcquireOrRenewAsync(TestToken)).Should().BeFalse();
        first.CurrentHolder.Should().Be("instance-b");
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Release_HandsTheRoleOverImmediately(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var time = new FakeTimeProvider();
        var role = NewRole();
        var first = CreateLease(host, time, role, "instance-a");
        var second = CreateLease(host, time, role, "instance-b");

        (await first.TryAcquireOrRenewAsync(TestToken)).Should().BeTrue();
        (await second.TryAcquireOrRenewAsync(TestToken)).Should().BeFalse();

        // Graceful shutdown: A expires its own row, so B takes over on its next attempt — no
        // LeaseDuration wait.
        await first.ReleaseAsync(TestToken);
        first.IsHeld.Should().BeFalse();
        time.Advance(TimeSpan.FromMilliseconds(1));
        (await second.TryAcquireOrRenewAsync(TestToken)).Should().BeTrue();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task IsHeld_TurnsFalseBeforeAnotherInstanceCanTakeOver(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var time = new FakeTimeProvider();
        var role = NewRole();
        var first = CreateLease(host, time, role, "instance-a");
        var second = CreateLease(host, time, role, "instance-b");

        (await first.TryAcquireOrRenewAsync(TestToken)).Should().BeTrue();

        // Between (LeaseDuration - HeldSafetyMargin) and LeaseDuration: A already answers "not
        // held" locally while B still cannot take the row — the window that guarantees the old
        // holder stops acting before a new one can start.
        time.Advance(TimeSpan.FromSeconds(27));
        first.IsHeld.Should().BeFalse();
        (await second.TryAcquireOrRenewAsync(TestToken)).Should().BeFalse();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task IndependentRoles_ElectIndependentHolders(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var time = new FakeTimeProvider();
        var actorsRole = NewRole();
        var maintenanceRole = NewRole();
        var instanceA = CreateLease(host, time, actorsRole, "instance-a");
        var instanceB = CreateLease(host, time, maintenanceRole, "instance-b");

        // Two roles, two holders — one process can be the holder for one concern and not another.
        (await instanceA.TryAcquireOrRenewAsync(TestToken)).Should().BeTrue();
        (await instanceB.TryAcquireOrRenewAsync(TestToken)).Should().BeTrue();
        instanceA.Role.Should().Be(actorsRole);
        instanceB.Role.Should().Be(maintenanceRole);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ConcurrentAcquisition_OnTwoNodes_ElectsExactlyOneHolder(StoreHost kind) {
        var nodeA = await fixture.GetHostAsync(kind);
        await using var nodeB = fixture.CreatePeer(nodeA);
        var time = new FakeTimeProvider();
        var role = NewRole();
        var first = CreateLease(nodeA, time, role, "instance-a");
        var second = CreateLease(nodeB, time, role, "instance-b");

        var results = await Task.WhenAll(
            first.TryAcquireOrRenewAsync(TestToken).AsTask(),
            second.TryAcquireOrRenewAsync(TestToken).AsTask());

        results.Count(acquired => acquired).Should().Be(1);
        (await nodeA.ScalarAsync<string>("SELECT owner FROM elarion_role_leases WHERE role = $1", role))
            .Should().Be(results[0] ? "instance-a" : "instance-b");
    }

    [Fact]
    public async Task Spec0157_FR014_WithoutARenewal_HoldEndedFires_BeforeAnotherInstanceCanTakeTheRole() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        var time = new FakeTimeProvider();
        var role = NewRole();
        var first = CreateLease(host, time, role, "instance-a");
        var second = CreateLease(host, time, role, "instance-b");
        first.HoldEnded.IsCancellationRequested.Should().BeTrue("nobody holds the role yet");

        await first.TryAcquireOrRenewAsync(TestToken);
        var ended = first.HoldEnded;
        // A worker that waits for something that never answers.
        var waiting = Task.Delay(Timeout.InfiniteTimeSpan, ended);

        time.Advance(TimeSpan.FromSeconds(24.9));
        ended.IsCancellationRequested.Should().BeFalse();
        time.Advance(TimeSpan.FromSeconds(0.1));
        ended.IsCancellationRequested.Should().BeTrue();
        first.IsHeld.Should().BeFalse();
        await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
        (await second.TryAcquireOrRenewAsync(TestToken)).Should().BeFalse("the worker has 5 seconds to stop");
        time.Advance(TimeSpan.FromSeconds(5));
        (await second.TryAcquireOrRenewAsync(TestToken)).Should().BeTrue();
    }

    [Fact]
    public async Task Spec0157_FR014_ARenewal_KeepsTheTokenOfTheHold() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        var time = new FakeTimeProvider();
        var lease = CreateLease(host, time, NewRole(), "instance-a");
        await lease.TryAcquireOrRenewAsync(TestToken);
        var ended = lease.HoldEnded;

        for (var renewal = 0; renewal < 6; renewal++) {
            time.Advance(TimeSpan.FromSeconds(10));
            (await lease.TryAcquireOrRenewAsync(TestToken)).Should().BeTrue();
        }

        ended.IsCancellationRequested.Should().BeFalse();
        lease.HoldEnded.Should().Be(ended);
        time.Advance(TimeSpan.FromSeconds(25));
        ended.IsCancellationRequested.Should().BeTrue("nobody renewed it after the sixth time");
    }

    [Fact]
    public async Task Spec0157_FR014_ARenewalThatFails_EndsNothing_AndHoldEndedFiresWhenTheHoldRunsOut() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        var time = new FakeTimeProvider();
        var lease = CreateLease(host, time, NewRole(), "instance-a");
        await lease.TryAcquireOrRenewAsync(TestToken);
        var ended = lease.HoldEnded;
        time.Advance(TimeSpan.FromSeconds(10));

        var renew = () => lease.TryAcquireOrRenewAsync(new CancellationToken(canceled: true)).AsTask();

        await renew.Should().ThrowAsync<OperationCanceledException>();
        ended.IsCancellationRequested.Should().BeFalse();
        lease.IsHeld.Should().BeTrue();
        time.Advance(TimeSpan.FromSeconds(15));
        ended.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0157_FR014_WhileARenewalHangs_HoldEndedFires_AndAHoldThatFollowsHasATokenOfItsOwn() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        var time = new FakeTimeProvider();
        var role = NewRole();
        var lease = CreateLease(host, time, role, "instance-a");
        await lease.TryAcquireOrRenewAsync(TestToken);
        var ended = lease.HoldEnded;
        time.Advance(TimeSpan.FromSeconds(10));

        // Somebody holds the row, so the statement of the renewal waits for it.
        await using var blocker = new NpgsqlConnection(host.ConnectionString);
        await blocker.OpenAsync(TestToken);
        await using var transaction = await blocker.BeginTransactionAsync(TestToken);
        await using (var command = new NpgsqlCommand("SELECT owner FROM elarion_role_leases WHERE role = $1 FOR UPDATE", blocker, transaction)) {
            command.Parameters.AddWithValue(role);
            await command.ExecuteScalarAsync(TestToken);
        }

        var renewal = lease.TryAcquireOrRenewAsync(TestToken).AsTask();
        time.Advance(TimeSpan.FromSeconds(15));
        ended.IsCancellationRequested.Should().BeTrue();
        lease.IsHeld.Should().BeFalse();
        renewal.IsCompleted.Should().BeFalse("the database has not answered yet");
        await transaction.RollbackAsync(TestToken);

        // The answer came 15 seconds after the attempt, which leaves 10 of the 25 seconds it is good for.
        (await renewal).Should().BeTrue();
        lease.IsHeld.Should().BeTrue();
        ended.IsCancellationRequested.Should().BeTrue("a hold that ended does not come back");
        lease.HoldEnded.IsCancellationRequested.Should().BeFalse();
        time.Advance(TimeSpan.FromSeconds(10));
        lease.HoldEnded.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0157_FR014_AnAnswerThatCameLaterThanTheHoldItGives_GivesNone() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        var time = new FakeTimeProvider();
        // Each look at the clock is 13 seconds after the last one: the statement is sent, and answered when 26 have passed.
        time.AutoAdvanceAmount = TimeSpan.FromSeconds(13);
        var lease = CreateLease(host, time, NewRole(), "instance-a");

        (await lease.TryAcquireOrRenewAsync(TestToken)).Should().BeFalse();

        lease.IsHeld.Should().BeFalse();
        lease.HoldEnded.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0157_FR014_WhenAnotherInstanceHasTheRole_HoldEndedFires_AndTheRoleComesBackWithANewToken() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        var time = new FakeTimeProvider();
        var role = NewRole();
        var lease = CreateLease(host, time, role, "instance-a");
        await lease.TryAcquireOrRenewAsync(TestToken);
        var ended = lease.HoldEnded;

        // As a node whose clock is ahead does it.
        await SetOwnerAsync("instance-b");
        (await lease.TryAcquireOrRenewAsync(TestToken)).Should().BeFalse();
        ended.IsCancellationRequested.Should().BeTrue();
        lease.HoldEnded.IsCancellationRequested.Should().BeTrue();

        await SetOwnerAsync("instance-a");
        (await lease.TryAcquireOrRenewAsync(TestToken)).Should().BeTrue();
        lease.HoldEnded.IsCancellationRequested.Should().BeFalse();
        lease.HoldEnded.Should().NotBe(ended);

        Task<string> SetOwnerAsync(string owner) {
            return host.ScalarAsync<string>("UPDATE elarion_role_leases SET owner = $1 WHERE role = $2 RETURNING owner", owner, role);
        }
    }

    [Fact]
    public async Task Spec0157_FR014_AtTheRelease_HoldEndedFires_BeforeTheRoleIsFree_AlsoWhenACallbackThrows() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        var time = new FakeTimeProvider();
        var role = NewRole();
        var first = CreateLease(host, time, role, "instance-a");
        var second = CreateLease(host, time, role, "instance-b");
        await first.TryAcquireOrRenewAsync(TestToken);
        string? ownsItMeanwhile = null;
        await using var failing = first.HoldEnded.Register(static () => throw new InvalidOperationException("The vendor is gone."));
        await using var closing = first.HoldEnded.Register(() => {
            using var connection = new NpgsqlConnection(host.ConnectionString);
            connection.Open();
            using var command = new NpgsqlCommand("SELECT owner FROM elarion_role_leases WHERE role = $1 AND expires_on_utc > $2", connection);
            command.Parameters.AddWithValue(role);
            command.Parameters.AddWithValue(time.GetUtcNow());
            ownsItMeanwhile = (string?)command.ExecuteScalar();
        });

        await first.ReleaseAsync(TestToken);

        ownsItMeanwhile.Should().Be("instance-a");
        first.HoldEnded.IsCancellationRequested.Should().BeTrue();
        (await second.TryAcquireOrRenewAsync(TestToken)).Should().BeTrue();
    }

    [Fact]
    public async Task Spec0157_FR014_AProcessThatHung_LearnsFromTheClock_WhenItsTimerIsLate() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        var clock = new FakeTimeProvider();
        var lease = CreateLease(host, new LateTimers(clock), NewRole(), "instance-a");
        await lease.TryAcquireOrRenewAsync(TestToken);
        var ended = lease.HoldEnded;

        clock.Advance(TimeSpan.FromMinutes(1));
        ended.IsCancellationRequested.Should().BeFalse("the timer did not run yet");
        lease.IsHeld.Should().BeFalse();
        lease.HoldEnded.IsCancellationRequested.Should().BeTrue();

        (await lease.TryAcquireOrRenewAsync(TestToken)).Should().BeTrue();
        ended.IsCancellationRequested.Should().BeTrue("who works under the hold before must stop");
        lease.HoldEnded.IsCancellationRequested.Should().BeFalse();
    }

    private static string NewRole() {
        return $"role-{Guid.CreateVersion7():N}";
    }

    private static PostgreSqlRoleLease CreateLease(
        StoreTestHost host, TimeProvider time, string role, string instanceId) {
        return new PostgreSqlRoleLease(
            host.Services.GetRequiredService<IServiceScopeFactory>(),
            new RoleLeaseOptions {
                RoleName = role,
                InstanceId = instanceId,
                LeaseDuration = TimeSpan.FromSeconds(30),
                RenewInterval = TimeSpan.FromSeconds(10),
                HeldSafetyMargin = TimeSpan.FromSeconds(5)
            },
            time,
            NullLogger<PostgreSqlRoleLease>.Instance);
    }

    /// <summary>A process whose timers have not run yet when it looks at the clock.</summary>
    private sealed class LateTimers(FakeTimeProvider clock) : TimeProvider {
        public override long TimestampFrequency => clock.TimestampFrequency;

        public override long GetTimestamp() {
            return clock.GetTimestamp();
        }

        public override DateTimeOffset GetUtcNow() {
            return clock.GetUtcNow();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
            return new FakeTimeProvider().CreateTimer(callback, state, dueTime, period);
        }
    }
}

/// <summary>A PostgreSQL store host per <see cref="StoreHost"/> whose migration plan created the role-lease table.</summary>
public sealed class PostgreSqlRoleLeaseFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddElarionPostgreSqlRoleLease(options => options.RoleName = "fixture-role");
    }
}
