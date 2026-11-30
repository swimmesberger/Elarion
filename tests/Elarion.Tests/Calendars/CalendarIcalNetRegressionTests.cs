using System.Diagnostics;
using System.Globalization;
using AwesomeAssertions;
using Elarion.Calendars;
using Xunit;
using static Elarion.Tests.Calendars.CalendarRecurrenceRfcTests;
using static Elarion.Tests.Calendars.CalendarTestFiles;

namespace Elarion.Tests.Calendars;

/// <summary>
/// Bugs reported against Ical.Net (https://github.com/ical-org/ical.net), ported as regression oracles (spec 0004 plan,
/// "Tests"). Each test names the issue it comes from; the expected values follow RFC 5545, which is where a few of them
/// differ from what the issue's reporter expected (noted per test). A new Ical.Net finding goes here, one test per issue
/// with its link.
/// </summary>
public sealed class CalendarIcalNetRegressionTests {
    private static CalendarEvent Series(string start, string rule, TimeZoneInfo? zone = null, TimeSpan? duration = null) {
        var value = DateTime.ParseExact(start, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        return new CalendarEvent {
            Uid = "regression",
            Start = zone is null ? CalendarDateTime.Utc(new DateTimeOffset(value, TimeSpan.Zero)) : CalendarDateTime.Zoned(value, zone),
            Duration = duration,
            RecurrenceRules = { Rule(rule) },
        };
    }

    private static CalendarEvent DateSeries(string start, string rule) => new() {
        Uid = "regression",
        Start = CalendarDateTime.FromDate(DateOnly.ParseExact(start, "yyyyMMdd", CultureInfo.InvariantCulture)),
        RecurrenceRules = { Rule(rule) },
    };

    private static IReadOnlyList<CalendarOccurrence> Expand(CalendarItem item, DateTimeOffset from, DateTimeOffset to) {
        var result = CalendarRecurrence.Expand([item], from, to);
        result.Errors.Should().BeEmpty();
        return result.Occurrences;
    }

    private static string Local(CalendarOccurrence occurrence) => occurrence.Start.Value.ToString("yyyyMMdd'T'HHmm", CultureInfo.InvariantCulture);

    private static string Date(CalendarOccurrence occurrence) => occurrence.Start.Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    // https://github.com/ical-org/ical.net/issues/1017: an hourly rule across the autumn change hung forever.
    [Fact]
    public void HourlyAcrossTheAutumnChange_Gives25OccurrencesInAnHourlyDay_WithoutHanging() {
        var chicago = TimeZones.Get("America/Chicago");
        var item = Series("20261101T003000", "FREQ=HOURLY", chicago, TimeSpan.FromMinutes(1));
        var from = item.Start!.Value.ToUtc()!.Value;
        var to = CalendarDateTime.Zoned(new DateTime(2026, 11, 2, 0, 30, 0), chicago).ToUtc()!.Value;
        var watch = Stopwatch.StartNew();

        var occurrences = Expand(item, from, to);

        occurrences.Should().HaveCount(25);
        occurrences.Select(o => o.StartUtc).Should().OnlyHaveUniqueItems();
        occurrences.Zip(occurrences.Skip(1), (a, b) => b.StartUtc - a.StartUtc).Should().AllBeEquivalentTo(TimeSpan.FromHours(1));
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
    }

    // https://github.com/ical-org/ical.net/pull/1016: after an instance moved forward out of the spring gap, every later
    // instance kept the moved time.
    [Theory]
    [InlineData("20250308T020000", "FREQ=DAILY;COUNT=3", new[] { "20250308T0200", "20250309T0300", "20250310T0200" })]
    [InlineData("20250302T020000", "FREQ=WEEKLY;COUNT=3", new[] { "20250302T0200", "20250309T0300", "20250316T0200" })]
    [InlineData("20250109T020000", "FREQ=MONTHLY;COUNT=4", new[] { "20250109T0200", "20250209T0200", "20250309T0300", "20250409T0200" })]
    [InlineData("20240309T020000", "FREQ=YEARLY;BYMONTH=3;BYMONTHDAY=9;COUNT=3", new[] { "20240309T0200", "20250309T0300", "20260309T0200" })]
    public void InstanceInTheSpringGap_MovesForward_AndTheNextOnesKeepTheStartTime(string start, string rule, string[] expected) {
        var occurrences = Expand(Series(start, rule, TimeZones.Get("America/New_York")), Utc(2024, 1, 1), Utc(2027, 1, 1));

        occurrences.Select(Local).Should().Equal(expected);
    }

    [Fact]
    public void DailyOnTheNineteenth_RunsAtTheStartTimeAfterTheSpringChange() {
        var occurrences = Expand(Series("20091030T020000", "FREQ=DAILY;BYMONTHDAY=19", TimeZones.Get("America/New_York")),
            Utc(2010, 3, 1), Utc(2010, 12, 1));

        occurrences.Should().NotBeEmpty().And.OnlyContain(o => o.Start.Value.Hour == 2);
    }

    // https://github.com/ical-org/ical.net/issues/856: BYDAY=4TH with BYSETPOS=4 exceeded DateTime.MaxValue. With BYMONTH,
    // 4TH is one date per year, so BYSETPOS=4 selects nothing (RFC 5545 §3.3.10); the reporter expected occurrences, but
    // the rule has none after its start. What matters is that it ends, quickly and without an exception.
    [Fact]
    public void BySetPositionBeyondTheSet_EndsWithoutOccurrences_InBoundedTime() {
        var watch = Stopwatch.StartNew();

        var result = CalendarRecurrence.Expand([Series("20241128T080000", "FREQ=YEARLY;BYMONTH=11;BYDAY=4TH;BYSETPOS=4;WKST=MO")],
            Utc(2025, 1, 1), Utc(2026, 1, 1), cancellationToken: TestContext.Current.CancellationToken);

        result.Occurrences.Should().BeEmpty();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
    }

    // https://github.com/ical-org/ical.net/issues/985: a value repeated in a BY list produced duplicates that consumed COUNT.
    [Theory]
    [InlineData("FREQ=YEARLY;COUNT=12;BYMONTH=1,2,3,1;BYMONTHDAY=15,30")]
    [InlineData("FREQ=YEARLY;COUNT=12;BYMONTH=1,2,3;BYMONTHDAY=15,30,15")]
    [InlineData("FREQ=YEARLY;COUNT=12;BYMONTH=1,2,3;BYMONTHDAY=15,30;BYHOUR=9,9")]
    public void RepeatedByValue_DoesNotDuplicateOrConsumeCount(string rule) {
        var baseline = Expand(Series("20080115T090000", "FREQ=YEARLY;COUNT=12;BYMONTH=1,2,3;BYMONTHDAY=15,30"), Utc(2008, 1, 1), Utc(2012, 1, 1));
        var repeated = Expand(Series("20080115T090000", rule), Utc(2008, 1, 1), Utc(2012, 1, 1));

        baseline.Should().HaveCount(12);
        Date(baseline[^1]).Should().Be("20100130");
        repeated.Select(o => o.StartUtc).Should().Equal(baseline.Select(o => o.StartUtc));
    }

    // The counterpart of issue 985 that deduplication within a period cannot catch: on the spring day 02:00 does not
    // exist and moves to 03:00, so BYHOUR=2,3 names two local times that are one instant. COUNT counts the rule's local
    // times, as RFC 5545 evaluates a rule before the recurrence set merges duplicates, so the series has one occurrence
    // fewer than COUNT.
    [Fact]
    public void TwoLocalTimesThatMeetInTheSpringGap_CountTwice_AndAppearOnce() {
        var vienna = TimeZones.Get("Europe/Vienna");

        var occurrences = Expand(Series("20260328T020000", "FREQ=DAILY;BYHOUR=2,3;COUNT=6", vienna), Utc(2026, 3, 27), Utc(2026, 4, 1));

        occurrences.Select(Local).Should().Equal("20260328T0200", "20260328T0300", "20260329T0300", "20260330T0200", "20260330T0300");
        occurrences.Select(o => o.StartUtc).Should().OnlyHaveUniqueItems();
    }

    // https://github.com/ical-org/ical.net/issues/866 and pull 1035: duplicates that were not adjacent survived.
    [Fact]
    public void InstanceFromTwoRulesAndAnExtraDate_AppearsOnce() {
        var item = Series("20260105T090000", "FREQ=WEEKLY;BYDAY=MO;COUNT=4");
        item.RecurrenceRules.Add(Rule("FREQ=DAILY;INTERVAL=7;COUNT=2"));
        item.RecurrenceDates.Add(CalendarDateTime.Utc(new DateTimeOffset(2026, 1, 12, 9, 0, 0, TimeSpan.Zero)));
        item.RecurrenceDates.Add(CalendarDateTime.Utc(new DateTimeOffset(2026, 1, 7, 9, 0, 0, TimeSpan.Zero)));

        var occurrences = Expand(item, Utc(2026, 1, 1), Utc(2026, 3, 1));

        occurrences.Select(Date).Should().Equal("20260105", "20260107", "20260112", "20260119", "20260126");
    }

    // https://github.com/ical-org/ical.net/pull/1037: an occurrence still running at the window's start was left out when
    // the event lasts longer than its interval.
    [Fact]
    public void OccurrencesStillRunningAtTheWindowStart_AreIncluded() {
        var item = Series("20260101T100000", "FREQ=DAILY", duration: TimeSpan.FromDays(3));

        var occurrences = Expand(item, new DateTimeOffset(2026, 1, 10, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 1, 10, 23, 0, 0, TimeSpan.Zero));

        occurrences.Select(Date).Should().Equal("20260107", "20260108", "20260109", "20260110");
    }

    // https://github.com/ical-org/ical.net/issues/890: positive and negative offsets in one BY list.
    [Fact]
    public void YearDayAndMonthDayWithBothSigns_FindTheFirstAndLastDays() {
        var occurrences = Expand(DateSeries("20250101", "FREQ=YEARLY;BYYEARDAY=-1,1;BYMONTHDAY=-1,1;COUNT=3"), Utc(2025, 1, 1), Utc(2027, 1, 1));

        occurrences.Select(Date).Should().Equal("20250101", "20251231", "20260101");
    }

    // The issue lists only 2 June: Elarion counts a DTSTART the rule does not match as the first instance, as RFC 5545
    // does for COUNT (and documents), so 1 June is there too.
    [Fact]
    public void NegativeMonthDayBeforeUntil_IsFound() {
        var occurrences = Expand(DateSeries("20250601", "FREQ=YEARLY;BYMONTH=6;BYMONTHDAY=2,-2;UNTIL=20250627"), Utc(2025, 1, 1), Utc(2027, 1, 1));

        occurrences.Select(Date).Should().Equal("20250601", "20250602");
    }

    // https://github.com/ical-org/ical.net/issues/924: a start that is not at the beginning of the rule's period.
    [Theory]
    [InlineData("FREQ=YEARLY;BYMONTH=12;BYMONTHDAY=1,30;BYWEEKNO=52;UNTIL=20340101")]
    [InlineData("FREQ=YEARLY;BYYEARDAY=-2;BYWEEKNO=52;UNTIL=20340101")]
    public void StartInsideWeek52_FindsTheSameDayInLaterWeeks52(string rule) {
        var occurrences = Expand(DateSeries("20291230", rule), Utc(2029, 1, 1), Utc(2035, 1, 1));

        occurrences.Select(Date).Should().Equal("20291230", "20331230");
    }

    // https://github.com/ical-org/ical.net/issues/986: a floating UNTIL against a zoned start was refused after an upgrade.
    // RFC 5545 asks for a UTC UNTIL there; a reader of user files accepts the floating one as a wall-clock end.
    [Fact]
    public async Task FloatingUntilAgainstAZonedStart_IsAcceptedAsAWallClockEnd() {
        TimeZones.Get("Africa/Johannesburg");
        var result = await ReadAsync(Calendar(Event("UID:a", "DTSTART;TZID=Africa/Johannesburg:20260405T000000",
            "RRULE:FREQ=WEEKLY;INTERVAL=1;BYDAY=SU;UNTIL=20260701T000000")));

        result.HasErrors.Should().BeFalse();
        var occurrences = result.Expand(Utc(2026, 1, 1), Utc(2027, 1, 1), cancellationToken: TestContext.Current.CancellationToken).Occurrences;
        occurrences.Should().HaveCount(13);
        Date(occurrences[^1]).Should().Be("20260628");
    }

    // https://github.com/ical-org/ical.net/issues/1006 (and 439): the VTIMEZONE of a southern-hemisphere zone had a wrong
    // TZOFFSETTO and DTSTART for daylight time, which Outlook then applied.
    [Theory]
    [InlineData("Australia/Sydney", "+1000", "+1100", "0200")]
    [InlineData("Pacific/Auckland", "+1200", "+1300", "0200")]
    [InlineData("Australia/Lord_Howe", "+1030", "+1100", "0200")]
    public void SouthernHemisphereTimeZone_WritesDaylightTimeWithItsOffsetsAndOnset(string id, string from, string to, string onset) {
        var zone = TimeZones.Get(id);

        var component = CalendarTimeZones.ToComponent(zone);

        var daylight = component.Components.Last(c => c.Name == "DAYLIGHT");
        daylight.FindProperty("TZOFFSETFROM")!.RawValue.Should().Be(from);
        daylight.FindProperty("TZOFFSETTO")!.RawValue.Should().Be(to);
        daylight.FindProperty("DTSTART")!.RawValue.Should().EndWith("T" + onset + "00");
        CalendarTimeZones.TryFromComponent(component, out var back, out _).Should().BeTrue();
        foreach (var instant in new[] { Utc(2027, 1, 15), Utc(2027, 7, 15) }) back.GetUtcOffset(instant).Should().Be(zone.GetUtcOffset(instant));
    }

    // https://github.com/ical-org/ical.net/issues/1010: a backslash in a text value was written unescaped.
    [Fact]
    public async Task BackslashInText_IsEscapedAndReadsBack() {
        var text = await WriteAsync([new CalendarEvent {
            Uid = "a", Timestamp = Utc(2026, 1, 1), Start = CalendarDateTime.Utc(Utc(2026, 1, 1)), Summary = @"C:\temp\new",
        }]);

        text.Should().Contain(@"SUMMARY:C:\\temp\\new");
        (await ReadAsync(text)).Events[0].Value!.Summary.Should().Be(@"C:\temp\new");
    }

    // https://github.com/ical-org/ical.net/issues/976: a copy shared its parameter collection with the original.
    [Fact]
    public void ClonedComponent_SharesNoPropertyOrParameterWithTheOriginal() {
        var original = new CalendarComponent("VEVENT") {
            Properties = { new CalendarProperty("DTSTART", "20260101T090000", new CalendarParameter("TZID", "Europe/Vienna")) },
        };

        var copy = original.Clone();
        copy.Properties[0].Parameters[0].Values[0] = "America/New_York";
        copy.Properties[0].Parameters.Add(new CalendarParameter("X-ONE", "1"));
        copy.Properties[0].RawValue = "20270101T090000";

        original.Properties[0].GetParameter("TZID").Should().Be("Europe/Vienna");
        original.Properties[0].Parameters.Should().ContainSingle();
        original.Properties[0].RawValue.Should().Be("20260101T090000");
    }

    // https://github.com/ical-org/ical.net/issues/792: parsing failed in certain cultures.
    [Theory]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    [InlineData("th-TH")]
    [InlineData("fa-IR")]
    public async Task ReadingAndWritingInAnotherCulture_GivesTheSameResult(string culture) {
        var source = Calendar(Event("UID:a", "DTSTAMP:20260101T000000Z", "DTSTART:20260315T093000Z", "DURATION:PT1H30M",
            "GEO:48.2082;16.3738", "PRIORITY:5", "RRULE:FREQ=WEEKLY;COUNT=3"));
        var invariant = await WriteAsync((await ReadAsync(source)).Items);
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try {
            var read = await ReadAsync(source);
            read.HasErrors.Should().BeFalse();
            read.Events[0].Value!.Geo.Should().Be((48.2082, 16.3738));
            (await WriteAsync(read.Items)).Should().Be(invariant);
        }
        finally {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // Ical.Net v6 removed arithmetic that let a date-only CalDateTime gain a time of day (its PR 727 and release notes).
    [Fact]
    public void Date_StaysADate_WhenMovedOrGivenATime() {
        var date = CalendarDateTime.FromDate(new DateOnly(2026, 3, 15));

        var moved = date.AddWallClock(TimeSpan.FromHours(30));
        var timed = date.WithValue(new DateTime(2026, 3, 20, 9, 30, 0));

        moved.Should().Be(CalendarDateTime.FromDate(new DateOnly(2026, 3, 16)));
        moved.IsDate.Should().BeTrue();
        timed.Should().Be(CalendarDateTime.FromDate(new DateOnly(2026, 3, 20)));
        timed.Value.TimeOfDay.Should().Be(TimeSpan.Zero);
    }

    // Ical.Net compared recurrence patterns through mutable lists, so a pattern changed after it was put into a set
    // (its issue 866 and the v5 RecurrencePattern changes).
    [Fact]
    public void RecurrenceRule_EqualsByItsParts_AndCopiesItsLists() {
        var hours = new List<int> { 9, 17 };
        var rule = new CalendarRecurrenceRule { Frequency = CalendarFrequency.Daily, ByHour = hours };
        var same = Rule("FREQ=DAILY;BYHOUR=9,17");

        hours.Add(12);

        rule.ByHour.Should().Equal(9, 17);
        rule.Should().Be(same);
        rule.GetHashCode().Should().Be(same.GetHashCode());
        rule.Should().NotBe(Rule("FREQ=DAILY;BYHOUR=17,9"));
        rule.Should().NotBe(rule with { Count = 3 });
    }

    // https://github.com/ical-org/ical.net/issues/910: Ical.Net v6 drops multiple RRULEs. Elarion keeps them (ADR-0109,
    // decision 8): the set is the union of each rule's instances, each rule counting its own COUNT, and an instance two
    // rules share is one occurrence.
    [Fact]
    public async Task SeveralRecurrenceRules_GiveTheUnionOfTheirInstances_EachWithItsOwnCount() {
        var read = await ReadAsync(Calendar(Event("UID:a", "DTSTAMP:20260101T000000Z", "DTSTART:20260105T090000Z",
            "RRULE:FREQ=WEEKLY;BYDAY=MO;COUNT=3", "RRULE:FREQ=DAILY;COUNT=2")));
        var item = read.Events[0].Value!;

        var occurrences = Expand(item, Utc(2026, 1, 1), Utc(2026, 2, 1));

        item.RecurrenceRules.Should().HaveCount(2);
        occurrences.Select(Date).Should().Equal("20260105", "20260106", "20260112", "20260119");
    }
}
