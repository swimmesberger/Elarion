using AwesomeAssertions;
using Elarion.Calendars;
using Elarion.Calendars.TimeZones;
using Xunit;
using static Elarion.Tests.Calendars.CalendarTestFiles;

namespace Elarion.Tests.Calendars;

/// <summary>
/// Legacy <c>TZID</c>s of the IANA <c>backward</c> file. Debian and Ubuntu ship them in a separate <c>tzdata-legacy</c>
/// package, so <c>US/Eastern</c> resolved on macOS and failed on a Linux CI image before the links were built in.
/// </summary>
public sealed class CalendarLegacyZoneIdTests {
    [Theory]
    [InlineData("US/Eastern", 13)]
    [InlineData("US/Pacific", 16)]
    [InlineData("Canada/Eastern", 13)]
    [InlineData("Asia/Calcutta", 3)]
    [InlineData("Europe/Kiev", 6)]
    [InlineData("GB", 8)]
    [InlineData("EST5EDT", 13)]
    public async Task LegacyId_ResolvesToTheZoneItLinksTo(string tzid, int utcHour) {
        var result = await ReadAsync(Calendar(Event("UID:a", $"DTSTART;TZID={tzid}:20260701T090000")));

        result.HasErrors.Should().BeFalse();
        var start = result.Events[0].Value!.Start!.Value;
        start.TimeZoneId.Should().Be(tzid);
        start.ToUtc()!.Value.UtcDateTime.Hour.Should().Be(utcHour, tzid);
    }

    [Fact]
    public void Link_IsTriedBothWays() {
        LegacyZoneIds.Alternatives("US/Eastern").Should().Equal("America/New_York");
        LegacyZoneIds.Alternatives("Europe/Kyiv").Should().Contain("Europe/Kiev");
        LegacyZoneIds.Alternatives("Europe/Vienna").Should().BeEmpty();
    }

    [Fact]
    public void EveryLink_NamesAZoneTheHostKnows_WithTheSameOffset() {
        foreach (var (legacy, target) in LegacyZoneIds.All) {
            var hasLegacy = TimeZoneInfo.TryFindSystemTimeZoneById(legacy, out var legacyZone);
            var hasTarget = TimeZoneInfo.TryFindSystemTimeZoneById(target, out var targetZone);
            (hasLegacy || hasTarget).Should().BeTrue($"{legacy} or {target} must be a zone");
            if (hasLegacy && hasTarget) legacyZone!.BaseUtcOffset.Should().Be(targetZone!.BaseUtcOffset, $"{legacy} links to {target}");
        }
    }

    [Theory]
    [InlineData("Universal")]
    [InlineData("Etc/Greenwich")]
    [InlineData("GMT0")]
    [InlineData("zulu")]
    public void UtcAlias_IsUtc(string tzid) {
        CalendarTimeZones.TryResolve(tzid, out var zone).Should().BeTrue();
        zone.Should().Be(TimeZoneInfo.Utc);
    }
}
