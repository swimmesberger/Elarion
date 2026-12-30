using Elarion.Abstractions.Scheduling;

namespace Elarion.Agents;

/// <summary>When an independent agent wakes by the clock (ADR-0328).</summary>
/// <param name="Cron">A cron expression of five fields: minute, hour, day of month, month, day of week.</param>
/// <param name="TimeZone">The name of the time zone its times are in, for example <c>Europe/Vienna</c>.</param>
public sealed record AgentSchedule(string Cron, string TimeZone) {
    /// <summary>The most characters the expression has.</summary>
    public const int MaxCronLength = 200;

    /// <summary>The shortest distance between two times on the clock.</summary>
    public static readonly TimeSpan ShortestDistance = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Why the schedule cannot be used, or <see langword="null"/>: it is not valid, never comes, or has two times on the clock that
    /// are less than <see cref="ShortestDistance"/> apart, on one day or across midnight.
    /// </summary>
    /// <param name="now">The time from which it is looked at.</param>
    public string? Check(DateTimeOffset now) {
        if (string.IsNullOrWhiteSpace(Cron) || Cron.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Length != 5)
            return "A schedule has five fields: minute, hour, day of month, month and day of week.";

        if (Cron.Length > MaxCronLength) return $"A schedule has up to {MaxCronLength} characters.";

        CronExpression cron;
        try {
            cron = CronExpression.Parse(Cron);
        }
        catch (FormatException ex) {
            return ex.Message;
        }

        if (!TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone, out _))
            return $"The server knows no time zone '{TimeZone}'.";

        DateTimeOffset first;
        try {
            first = cron.GetNextOccurrence(now);
        }
        catch (InvalidOperationException) {
            return "The schedule does not come within the next five years.";
        }

        // Every day it comes has the same times, so one such day and the first time of the day after it show the shortest
        // distance on the clock. In UTC, because the nights on which the clock changes are left out.
        var day = new DateTimeOffset(first.Date, TimeSpan.Zero);
        first = cron.GetNextOccurrence(day.AddTicks(-1));
        for (var (time, end) = (first, day.AddDays(1)); time < end;) {
            var next = NextOnClock(cron, time, end, first);
            if (next - time < ShortestDistance)
                return $"The schedule comes at {time:HH:mm} and at {next:HH:mm}. Two of its times have to be "
                       + $"{ShortestDistance.TotalMinutes:0} minutes apart.";
            time = next;
        }

        return null;
    }

    /// <summary>How often it comes on a day on which it does; 0 when it does not come within five years.</summary>
    /// <param name="now">The time from which the day is looked for.</param>
    public int TimesPerDay(DateTimeOffset now) {
        var cron = CronExpression.Parse(Cron);
        try {
            var day = new DateTimeOffset(cron.GetNextOccurrence(now).Date, TimeSpan.Zero);
            var times = 0;
            for (var time = cron.GetNextOccurrence(day.AddTicks(-1)); time < day.AddDays(1); time = cron.GetNextOccurrence(time)) times++;
            return times;
        }
        catch (InvalidOperationException) {
            return 0;
        }
    }

    /// <summary>The next time it comes after <paramref name="after"/>, or <see langword="null"/> when it does not within five years.</summary>
    /// <param name="after">The time after which it is looked for.</param>
    public DateTimeOffset? NextAfter(DateTimeOffset after) {
        try {
            return CronExpression.Parse(Cron).GetNextOccurrence(after, TimeZoneInfo.FindSystemTimeZoneById(TimeZone)).ToUniversalTime();
        }
        catch (InvalidOperationException) {
            return null;
        }
    }

    // The next time of the day, or the first one of the day after, whether the schedule comes on that day or not.
    private static DateTimeOffset NextOnClock(CronExpression cron, DateTimeOffset time, DateTimeOffset end, DateTimeOffset first) {
        try {
            if (cron.GetNextOccurrence(time) is var next && next < end) return next;
        }
        catch (InvalidOperationException) {
            // It was the last one within five years.
        }

        return first.AddDays(1);
    }
}
