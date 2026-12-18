using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Scheduling;
using Elarion.Abstractions.Substitution;
using Elarion.Jobs;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The times of a schedule (spec 0069) with a controlled clock and no database: the next time, the times missed, the
/// planned time, the first time, clock changes, and the configuration a schedule is read from.
/// </summary>
public sealed class ScheduleClockTests {
    private static readonly TimeZoneInfo Vienna = TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna");
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly TimeZoneInfo LordHowe = TimeZoneInfo.FindSystemTimeZoneById("Australia/Lord_Howe");

    private static DateTimeOffset Utc(int year, int month, int day, int hour, int minute = 0) {
        return new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero);
    }

    [Fact]
    public void Spec0069_FR011_ASkippedLocalTimeRunsAtTheEndOfTheGap_InVienna() {
        // 2026-03-29: 02:00 CET becomes 03:00 CEST (01:00 UTC); 02:30 does not exist that night.
        var cron = CronExpression.Parse("30 2 * * *");
        Assert.Equal(Utc(2026, 3, 29, 1), cron.GetNextOccurrence(Utc(2026, 3, 28, 23), Vienna));
        // The next night runs at 02:30 CEST again.
        Assert.Equal(Utc(2026, 3, 30, 0, 30), cron.GetNextOccurrence(Utc(2026, 3, 29, 1), Vienna));
    }

    [Fact]
    public void Spec0069_FR011_ASkippedLocalTimeRunsAtTheEndOfTheGap_InNewYork() {
        // 2026-03-08: 02:00 EST becomes 03:00 EDT (07:00 UTC).
        var cron = CronExpression.Parse("30 2 * * *");
        Assert.Equal(Utc(2026, 3, 8, 7), cron.GetNextOccurrence(Utc(2026, 3, 8, 5), NewYork));
    }

    [Fact]
    public void Spec0069_FR011_ASkippedLocalTimeRunsAtTheEndOfTheGap_OnLordHowe_WhoseClockMovesHalfAnHour() {
        // 2026-10-04: 02:00 (+10:30) becomes 02:30 (+11), 15:30 UTC the day before; 02:15 does not exist.
        var cron = CronExpression.Parse("15 2 * * *");
        Assert.Equal(Utc(2026, 10, 3, 15, 30), cron.GetNextOccurrence(Utc(2026, 10, 3, 12), LordHowe));
    }

    [Fact]
    public void Spec0069_FR011_SeveralSkippedTimesRunOnceAtTheEndOfTheGap() {
        var cron = CronExpression.Parse("0,20,40 2 * * *");
        var first = cron.GetNextOccurrence(Utc(2026, 3, 28, 23), Vienna);
        Assert.Equal(Utc(2026, 3, 29, 1), first);
        // After the gap's end the next time is the next night's 02:00.
        Assert.Equal(Utc(2026, 3, 30, 0), cron.GetNextOccurrence(first, Vienna));
    }

    [Fact]
    public void Spec0069_FR011_AnExpressionOfEveryHourSkipsTheGap_ForItsNextHourRunsAnyway() {
        var cron = CronExpression.Parse("0 * * * *");
        // 01:00 CET is 00:00 UTC; 02:00 is skipped, and 03:00 CEST (01:00 UTC) is the next.
        Assert.Equal(Utc(2026, 3, 29, 1), cron.GetNextOccurrence(Utc(2026, 3, 29, 0), Vienna));
        Assert.Equal(Utc(2026, 3, 29, 2), cron.GetNextOccurrence(Utc(2026, 3, 29, 1), Vienna));
    }

    [Fact]
    public void Spec0069_FR011_ARepeatedLocalTimeRunsOnce_InVienna() {
        // 2026-10-25: 03:00 CEST becomes 02:00 CET (01:00 UTC); 02:30 happens at 00:30 and at 01:30 UTC.
        var cron = CronExpression.Parse("30 2 * * *");
        var once = cron.GetNextOccurrence(Utc(2026, 10, 24, 22), Vienna);
        Assert.Equal(Utc(2026, 10, 25, 1, 30), once);
        Assert.Equal(Utc(2026, 10, 26, 1, 30), cron.GetNextOccurrence(once, Vienna));
        // Asked from inside the repeated hour, before its standard pass, it still answers that pass.
        Assert.Equal(Utc(2026, 10, 25, 1, 30), cron.GetNextOccurrence(Utc(2026, 10, 25, 0, 45), Vienna));
    }

    [Fact]
    public void Spec0069_FR011_ARepeatedLocalTimeRunsOnce_InNewYork() {
        // 2026-11-01: 02:00 EDT becomes 01:00 EST (06:00 UTC); 01:30 happens at 05:30 and at 06:30 UTC.
        var cron = CronExpression.Parse("30 1 * * *");
        var once = cron.GetNextOccurrence(Utc(2026, 11, 1, 3), NewYork);
        Assert.Equal(Utc(2026, 11, 1, 6, 30), once);
        Assert.Equal(Utc(2026, 11, 2, 6, 30), cron.GetNextOccurrence(once, NewYork));
    }

    [Fact]
    public void Spec0069_FR011_ARepeatedLocalTimeRunsOnce_OnLordHowe() {
        // 2026-04-05: 02:00 (+11) becomes 01:30 (+10:30); 01:45 happens at 14:45 and at 15:15 UTC the day before.
        var cron = CronExpression.Parse("45 1 * * *");
        var once = cron.GetNextOccurrence(Utc(2026, 4, 4, 12), LordHowe);
        Assert.Equal(Utc(2026, 4, 4, 15, 15), once);
        Assert.Equal(Utc(2026, 4, 5, 15, 15), cron.GetNextOccurrence(once, LordHowe));
    }

    [Fact]
    public void Spec0069_FR011_UtcHasNoClockChange() {
        var cron = CronExpression.Parse("30 2 * * *");
        Assert.Equal(Utc(2026, 3, 29, 2, 30), cron.GetNextOccurrence(Utc(2026, 3, 29, 0), TimeZoneInfo.Utc));
        Assert.Equal(Utc(2026, 10, 25, 2, 30), cron.GetNextOccurrence(Utc(2026, 10, 25, 0), TimeZoneInfo.Utc));
    }

    [Fact]
    public void Spec0069_FR008_TimesMissedWhileNoNodeRan_LeadToOneRun_PlannedForTheLast() {
        var hourly = ScheduleClock.Parse("0 * * * *", null, null);
        var handled = Utc(2026, 6, 1, 0, 10);
        Assert.Equal(Utc(2026, 6, 3, 17), hourly.LastDue(handled, Utc(2026, 6, 3, 17, 25)));
        Assert.Null(hourly.LastDue(handled, Utc(2026, 6, 1, 0, 59)));

        var everyMinute = ScheduleClock.Parse(null, null, "1m");
        Assert.Equal(Utc(2026, 6, 1, 0, 59), everyMinute.LastDue(Utc(2026, 6, 1, 0, 0), Utc(2026, 6, 1, 0, 59).AddSeconds(30)));

        // A rare expression whose last time lies far back.
        var yearly = ScheduleClock.Parse("0 0 1 1 *", null, null);
        Assert.Equal(Utc(2026, 1, 1, 0), yearly.LastDue(Utc(2024, 6, 1, 0), Utc(2026, 6, 1, 0)));
    }

    [Fact]
    public void Spec0069_FR008_TheLastTimeOfAnExpressionThatRunsEverySecondIsFound_AfterAWeek() {
        var everySecond = ScheduleClock.Parse("* * * * * *", null, null);
        var now = Utc(2026, 6, 8, 12).AddSeconds(17);
        Assert.Equal(now, everySecond.LastDue(Utc(2026, 6, 1, 12), now));
    }

    [Fact]
    public void Spec0069_FR009_ACronScheduleSeenForTheFirstTimeStartsAtItsNextTime_AnIntervalAtOnce() {
        var now = Utc(2026, 6, 1, 10, 30);
        var cron = ScheduleClock.Parse("0 3 * * *", "Europe/Vienna", null);
        var handled = cron.FirstHandledUntil(now);
        Assert.Null(cron.LastDue(handled, now));
        Assert.Equal(Utc(2026, 6, 2, 1), cron.Next(handled));

        var every = ScheduleClock.Parse(null, null, "15m");
        Assert.Equal(now, every.LastDue(every.FirstHandledUntil(now), now));
    }

    [Fact]
    public void Spec0069_FR010_EveryCountsFromTheTimeTheScheduleLastHandled() {
        var every = ScheduleClock.Parse(null, null, "1h");
        var last = Utc(2026, 6, 1, 10, 17);
        Assert.Equal(Utc(2026, 6, 1, 11, 17), every.Next(last));
        Assert.Null(every.LastDue(last, Utc(2026, 6, 1, 11, 16)));
    }

    [Theory]
    [InlineData("0 3 * * *", null, "1h", "not both")]
    [InlineData(null, null, null, "needs Cron or Every")]
    [InlineData("0 3 * *", null, null, "cannot be read")]
    [InlineData("0 3 * * *", "Mars/Olympus_Mons", null, "not known")]
    [InlineData(null, null, "5s", "[NodeTimer]")]
    [InlineData(null, null, "soon", "cannot be read")]
    [InlineData(null, "Europe/Vienna", "1h", "TimeZone belongs to Cron")]
    public void Spec0069_FR003_AScheduleThatCannotBeUsedIsRefused_WithWhy(string? cron, string? timeZone, string? every,
        string reason) {
        var refused = Assert.Throws<FormatException>(() => ScheduleClock.Parse(cron, timeZone, every));
        Assert.Contains(reason, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Spec0069_FR005_PlaceholdersResolveThroughTheVariableSource_AndEnabledFollowsTheScheduledJobRules() {
        var variables = new Variables { ["nightly"] = "0 4 * * *", ["on"] = "false" };
        var resolved = ResolvedJobSchedule.Resolve(Job(new JobSchedule {
            Cron = "${nightly}", TimeZone = "${zone:-Europe/Vienna}", Enabled = "${on}", CreateCommand = static () => new object()
        }), variables);
        Assert.Equal("0 4 * * *", resolved.Clock.Cron);
        Assert.Equal("Europe/Vienna", resolved.Clock.TimeZone);
        Assert.False(resolved.Enabled);

        // An unset placeholder of Enabled means on, as for [ScheduledJob].
        Assert.True(ResolvedJobSchedule.Resolve(Job(new JobSchedule {
            Every = "1h", Enabled = "${unset}", CreateCommand = static () => new object()
        }), variables).Enabled);
    }

    [Fact]
    public void Spec0069_FR005_TheHostRefusesToStartWithAConfiguredValueTheBuildWouldHaveRejected() {
        var variables = new Variables { ["every"] = "2s" };
        var set = new JobScheduleSet(Catalog(Job(new JobSchedule { Every = "${every}", CreateCommand = static () => new object() })),
            variables, NullLogger.Instance);
        var refused = Assert.Throws<InvalidOperationException>(set.Validate);
        Assert.Contains("'cleanup'", refused.Message, StringComparison.Ordinal);
        Assert.Contains("under ten seconds", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Spec0069_FR006_AChangedConfigurationValueTakesEffect_AndAnInvalidOneKeepsTheLastValid() {
        var variables = new Variables { ["every"] = "1h" };
        var set = new JobScheduleSet(Catalog(Job(new JobSchedule { Every = "${every}", CreateCommand = static () => new object() })),
            variables, NullLogger.Instance);
        Assert.Equal("1h", Assert.Single(set.Current()).Clock.Every);

        variables["every"] = "30m";
        Assert.Equal("30m", Assert.Single(set.Current()).Clock.Every);

        variables["every"] = "never";
        Assert.Equal("30m", Assert.Single(set.Current()).Clock.Every);
    }

    private static JobDescriptor Job(JobSchedule schedule) {
        return new JobDescriptor {
            Name = "cleanup", Module = "Tests", CommandType = typeof(object), HandlerType = typeof(ScheduleClockTests),
            Serialize = static (_, _) => "{}", Deserialize = static (_, _) => new object(),
            DispatchAsync = static (_, _, _) => ValueTask.FromResult<Elarion.Abstractions.AppError?>(null),
            Schedule = schedule
        };
    }

    private static JobCatalog Catalog(JobDescriptor job) {
        return new JobCatalog([job]);
    }

    private sealed class Variables : Dictionary<string, string?>, IVariableSource;
}
