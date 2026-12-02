using AwesomeAssertions;
using Elarion.EntityFrameworkCore.LeasedWork;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Elarion.Tests.LeasedWork;

/// <summary>
/// The ADR-0132 bring-forward rule against real PostgreSQL: a request makes a recurring row due at the earliest time
/// the spacing allows, never later than it was due, and never while it backs off. Time is passed explicitly.
/// </summary>
[Trait("Category", "Integration")]
public sealed class LeasedWorkBringForwardIntegrationTests(PostgreSqlLeasedWorkFixture fixture)
    : IClassFixture<PostgreSqlLeasedWorkFixture> {
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Spacing = TimeSpan.FromMinutes(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LeasedWorkBringForward<TestFeed> Request(DateTimeOffset now) =>
        new() {
            DueAt = feed => feed.NextRunAtUtc,
            NowUtc = now,
            LastAttemptAt = feed => feed.LastAttemptAtUtc,
            MinSpacing = Spacing,
            BackingOff = feed => feed.Failures > 0
        };

    private async Task<(string Source, Guid Id)> SeedAsync(
        DateTimeOffset? nextRunAt,
        DateTimeOffset? lastAttemptAt = null,
        int failures = 0,
        DateTimeOffset? lockedUntil = null) {
        var source = $"test-{Guid.CreateVersion7():N}";
        var id = Guid.CreateVersion7();
        await using var context = fixture.CreateContext();
        context.Feeds.Add(new TestFeed {
            Id = id,
            Source = source,
            NextRunAtUtc = nextRunAt,
            DueAtUtc = nextRunAt ?? T0,
            LastAttemptAtUtc = lastAttemptAt,
            Failures = failures,
            LockedUntilUtc = lockedUntil
        });
        await context.SaveChangesAsync(Ct);
        return (source, id);
    }

    private async Task<TestFeed> ReadAsync(Guid id) {
        await using var context = fixture.CreateContext();
        return await context.Feeds.AsNoTracking().SingleAsync(feed => feed.Id == id, Ct);
    }

    private async Task<int> BringForwardAsync(string source, LeasedWorkBringForward<TestFeed> request) {
        await using var context = fixture.CreateContext();
        return await context.Feeds.Where(feed => feed.Source == source).BringForwardAsync(request, Ct);
    }

    [Fact]
    public async Task ARowDueLater_WhoseLastAttemptIsLongAgo_BecomesDueNow() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var (source, id) = await SeedAsync(T0.AddMinutes(10), lastAttemptAt: T0.AddMinutes(-5));

        (await BringForwardAsync(source, Request(T0))).Should().Be(1);

        (await ReadAsync(id)).NextRunAtUtc.Should().Be(T0);
    }

    [Fact]
    public async Task ARowAttemptedWithinTheSpacing_BecomesDueTheSpacingAfterThatAttemptBegan() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var (source, id) = await SeedAsync(T0.AddMinutes(10), lastAttemptAt: T0.AddSeconds(-20));

        (await BringForwardAsync(source, Request(T0))).Should().Be(1);
        // A second request inside the same spacing changes nothing: the row is already due at that time.
        (await BringForwardAsync(source, Request(T0.AddSeconds(10)))).Should().Be(0);

        (await ReadAsync(id)).NextRunAtUtc.Should().Be(T0.AddSeconds(40));
    }

    [Fact]
    public async Task ARowAlreadyDueSooner_OrOverdue_IsLeftAlone() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var (overdueSource, overdue) = await SeedAsync(T0.AddMinutes(-3), lastAttemptAt: T0.AddMinutes(-13));
        // Due in 30 s, but the spacing would allow it only in 50 s: the request must not push it back.
        var (soonSource, soon) = await SeedAsync(T0.AddSeconds(30), lastAttemptAt: T0.AddSeconds(-10));

        (await BringForwardAsync(overdueSource, Request(T0))).Should().Be(0);
        (await BringForwardAsync(soonSource, Request(T0))).Should().Be(0);

        (await ReadAsync(overdue)).NextRunAtUtc.Should().Be(T0.AddMinutes(-3));
        (await ReadAsync(soon)).NextRunAtUtc.Should().Be(T0.AddSeconds(30));
    }

    [Fact]
    public async Task ARowBackingOff_IsLeftAlone() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var (source, id) = await SeedAsync(T0.AddMinutes(15), lastAttemptAt: T0.AddMinutes(-5), failures: 2);

        (await BringForwardAsync(source, Request(T0))).Should().Be(0);

        (await ReadAsync(id)).NextRunAtUtc.Should().Be(T0.AddMinutes(15));
    }

    [Fact]
    public async Task ARowNeverAttempted_OrNotScheduled_BecomesDueNow() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var (neverSource, never) = await SeedAsync(T0.AddMinutes(10));
        var (unscheduledSource, unscheduled) = await SeedAsync(nextRunAt: null, lastAttemptAt: T0.AddSeconds(-20));

        (await BringForwardAsync(neverSource, Request(T0))).Should().Be(1);
        (await BringForwardAsync(unscheduledSource, Request(T0))).Should().Be(1);

        (await ReadAsync(never)).NextRunAtUtc.Should().Be(T0);
        (await ReadAsync(unscheduled)).NextRunAtUtc.Should().Be(T0.AddSeconds(40));
    }

    [Fact]
    public async Task WithoutSpacing_EveryRowDueLaterBecomesDueNow_AndANonNullableColumnIsWritten() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var (source, id) = await SeedAsync(T0.AddMinutes(10), lastAttemptAt: T0.AddSeconds(-1));

        (await BringForwardAsync(source, new LeasedWorkBringForward<TestFeed> { DueAt = feed => feed.DueAtUtc, NowUtc = T0 }))
            .Should().Be(1);

        var row = await ReadAsync(id);
        row.DueAtUtc.Should().Be(T0);
        row.NextRunAtUtc.Should().Be(T0.AddMinutes(10));
    }

    [Fact]
    public async Task TheRequest_RollsBackWithTheCallersTransaction_AndLeavesTheLeaseColumnsAlone() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var visibleAfter = T0.AddMinutes(5);
        var (source, id) = await SeedAsync(T0.AddMinutes(10), lockedUntil: visibleAfter);

        await using (var context = fixture.CreateContext()) {
            await using var transaction = await context.Database.BeginTransactionAsync(Ct);
            (await context.Feeds.Where(feed => feed.Source == source).BringForwardAsync(Request(T0), Ct)).Should().Be(1);
            await transaction.RollbackAsync(Ct);
        }

        (await ReadAsync(id)).NextRunAtUtc.Should().Be(T0.AddMinutes(10));

        (await BringForwardAsync(source, Request(T0))).Should().Be(1);
        var row = await ReadAsync(id);
        row.NextRunAtUtc.Should().Be(T0);
        // The visibility deadline a finalize wrote still keeps the claim away, however soon the row is due.
        row.LockedUntilUtc.Should().Be(visibleAfter);
        await using var claiming = fixture.CreateContext();
        (await claiming.Feeds.ClaimPendingAsync(new LeasedWorkClaim<TestFeed> {
            LockId = Guid.CreateVersion7(),
            NowUtc = T0.AddMinutes(1),
            LeaseUntilUtc = T0.AddMinutes(3),
            BatchSize = 1,
            Eligible = feed => feed.Source == source && feed.NextRunAtUtc <= T0.AddMinutes(1),
            OrderBy = feeds => feeds.OrderBy(feed => feed.NextRunAtUtc)
        }, Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task ARequestTheStatementCannotExpress_IsRejected() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var context = fixture.CreateContext();

        var noLastAttempt = () => context.Feeds.BringForwardAsync(
            new LeasedWorkBringForward<TestFeed> { DueAt = feed => feed.NextRunAtUtc, NowUtc = T0, MinSpacing = Spacing }, Ct);
        var notAColumn = () => context.Feeds.BringForwardAsync(
            new LeasedWorkBringForward<TestFeed> { DueAt = feed => feed.NextRunAtUtc ?? T0, NowUtc = T0 }, Ct);
        var negative = () => context.Feeds.BringForwardAsync(
            new LeasedWorkBringForward<TestFeed> {
                DueAt = feed => feed.NextRunAtUtc, NowUtc = T0, MinSpacing = -Spacing
            }, Ct);

        (await noLastAttempt.Should().ThrowAsync<ArgumentException>()).WithMessage("*LastAttemptAt*");
        (await notAColumn.Should().ThrowAsync<ArgumentException>()).WithMessage("*property of the row*");
        (await negative.Should().ThrowAsync<ArgumentException>()).WithMessage("*negative*");
    }
}
