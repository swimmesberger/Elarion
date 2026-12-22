using System.Globalization;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Scheduling;
using Elarion.Abstractions.Substitution;
using Elarion.Scheduling;

namespace Elarion.Jobs;

/// <summary>
/// The times of one schedule (spec 0069, FR-008 to FR-011): its cron expression in its time zone, or its interval, and
/// what the job store asks of them. No next time is stored: a worker computes it from the time the schedule is handled
/// up to and its own definition, so nodes with different code never overwrite each other's next time.
/// </summary>
internal sealed class ScheduleClock {
    /// <summary>The shortest interval a schedule may have; anything more often is a node timer's or an enqueue's.</summary>
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(10);

    // How far back the search for the last passed cron time looks before it widens: an expression has a time in one of
    // these windows before now unless its times are more than a year apart.
    private static readonly TimeSpan[] Windows = [
        TimeSpan.FromMinutes(1), TimeSpan.FromHours(1), TimeSpan.FromDays(1), TimeSpan.FromDays(32), TimeSpan.FromDays(400)
    ];

    private readonly CronExpression? _cron;
    private readonly TimeZoneInfo _zone;
    private readonly TimeSpan _every;

    private ScheduleClock(string? cron, string? timeZone, string? every, CronExpression? expression, TimeZoneInfo zone,
        TimeSpan interval) {
        Cron = cron;
        TimeZone = timeZone;
        Every = every;
        _cron = expression;
        _zone = zone;
        _every = interval;
    }

    /// <summary>The cron expression; <see langword="null"/> for an interval.</summary>
    public string? Cron { get; }

    /// <summary>The time zone of the cron expression as named; <see langword="null"/> for UTC or an interval.</summary>
    public string? TimeZone { get; }

    /// <summary>The interval as written; <see langword="null"/> for a cron expression.</summary>
    public string? Every { get; }

    /// <summary>
    /// Reads a definition whose placeholders are resolved: a cron expression with an optional time zone, or an interval
    /// of at least <see cref="MinimumInterval"/>.
    /// </summary>
    /// <exception cref="FormatException">Both or neither, a value that cannot be read, an unknown time zone, or an interval under ten seconds; the message says which.</exception>
    public static ScheduleClock Parse(string? cron, string? timeZone, string? every) {
        var hasCron = !string.IsNullOrWhiteSpace(cron);
        var hasEvery = !string.IsNullOrWhiteSpace(every);
        if (hasCron == hasEvery)
            throw new FormatException(hasCron
                ? "a schedule has either Cron or Every, not both"
                : "a schedule needs Cron or Every");

        if (hasEvery) {
            if (!string.IsNullOrWhiteSpace(timeZone))
                throw new FormatException("TimeZone belongs to Cron; Every counts time, which has no zone");

            TimeSpan interval;
            try {
                interval = Durations.Parse(every!.Trim());
            }
            catch (FormatException ex) {
                throw new FormatException($"Every '{every}' cannot be read: {ex.Message}", ex);
            }

            if (interval < MinimumInterval)
                throw new FormatException(
                    $"Every '{every}' is under ten seconds; work that often belongs to a node timer ([NodeTimer]) or to a "
                    + "job a caller enqueues");

            return new ScheduleClock(null, null, every, null, TimeZoneInfo.Utc, interval);
        }

        CronExpression expression;
        try {
            expression = CronExpression.Parse(cron!);
        }
        catch (FormatException ex) {
            throw new FormatException($"Cron '{cron}' cannot be read: {ex.Message}", ex);
        }

        var zone = TimeZoneInfo.Utc;
        if (!string.IsNullOrWhiteSpace(timeZone)) {
            try {
                zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone.Trim());
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) {
                throw new FormatException($"the time zone '{timeZone}' is not known on this machine", ex);
            }
        }

        return new ScheduleClock(cron, string.IsNullOrWhiteSpace(timeZone) ? null : timeZone, null, expression, zone,
            TimeSpan.Zero);
    }

    /// <summary>The first time after <paramref name="handledUntil"/>: the next cron time, or the interval added.</summary>
    public DateTimeOffset Next(DateTimeOffset handledUntil) {
        return _cron is { } cron ? cron.GetNextOccurrence(handledUntil, _zone) : handledUntil + _every;
    }

    /// <summary>
    /// The last time after <paramref name="handledUntil"/> that has passed by <paramref name="now"/>, which a run then is
    /// planned for (FR-008, FR-016); <see langword="null"/> when none has.
    /// </summary>
    public DateTimeOffset? LastDue(DateTimeOffset handledUntil, DateTimeOffset now) {
        var first = Next(handledUntil);
        if (first > now) return null;

        if (_cron is null) {
            var steps = (now - handledUntil).Ticks / _every.Ticks;
            return handledUntil + TimeSpan.FromTicks(_every.Ticks * steps);
        }

        // The times between could be many (every second, after a downtime of a week): look back from now in widening
        // windows for the first time inside one, then walk to the last.
        foreach (var window in Windows) {
            var start = now - window;
            if (start <= handledUntil) break;

            var candidate = Next(start);
            if (candidate <= now) return Walk(candidate, now);
        }

        return Walk(first, now);
    }

    /// <summary>
    /// The time a schedule seen for the first time is handled up to (FR-009): now for a cron expression, which starts at
    /// its next time, and one interval back for an interval, which starts at once.
    /// </summary>
    public DateTimeOffset FirstHandledUntil(DateTimeOffset now) {
        return _cron is null ? now - _every : now;
    }

    /// <inheritdoc />
    public override string ToString() {
        return _cron is null
            ? "every " + Every
            : TimeZone is null ? "cron " + Cron : string.Create(CultureInfo.InvariantCulture, $"cron {Cron} in {TimeZone}");
    }

    private DateTimeOffset Walk(DateTimeOffset from, DateTimeOffset now) {
        var last = from;
        while (Next(last) is var next && next <= now) last = next;
        return last;
    }
}

/// <summary>
/// A job's schedule as this node reads it now (FR-005, FR-006): the placeholders resolved through the variable source
/// the host registers (the one <c>[NodeTimer]</c> resolves through), the clock and whether the schedule is switched on.
/// </summary>
/// <param name="Job">The job.</param>
/// <param name="Clock">Its times.</param>
/// <param name="Enabled">Whether it enqueues.</param>
internal sealed record ResolvedJobSchedule(JobDescriptor Job, ScheduleClock Clock, bool Enabled) {
    /// <summary>The job's schedule; the descriptor has one.</summary>
    public JobSchedule Schedule => Job.Schedule!;

    /// <summary>
    /// Resolves the schedule of <paramref name="job"/> against <paramref name="variables"/>, as the build would have read
    /// the values.
    /// </summary>
    /// <exception cref="FormatException">A value the build would have rejected; the message names the job and the value.</exception>
    public static ResolvedJobSchedule Resolve(JobDescriptor job, IVariableSource variables) {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(variables);
        var schedule = job.Schedule ?? throw new ArgumentException($"The job '{job.Name}' has no schedule.", nameof(job));
        try {
            var clock = ScheduleClock.Parse(
                ResolveValue(schedule.Cron, variables), ResolveValue(schedule.TimeZone, variables),
                ResolveValue(schedule.Every, variables));
            return new ResolvedJobSchedule(job, clock, ReadEnabled(schedule.Enabled, variables));
        }
        catch (FormatException ex) {
            throw new FormatException($"The schedule of the job '{job.Name}' cannot be used: {ex.Message}.", ex);
        }
    }

    /// <summary>The resolved values, to tell whether a configuration change changed anything.</summary>
    public static string Signature(JobSchedule schedule, IVariableSource variables) {
        return string.Join('\u001f', Text(schedule.Cron), Text(schedule.TimeZone), Text(schedule.Every),
            Text(schedule.Enabled));

        string Text(string? value) {
            try {
                return value is null ? "\u0000" : VariableSubstitution.Resolve(value, variables) ?? "\u0001";
            }
            catch (FormatException) {
                return "\u0002" + value;
            }
        }
    }

    private static string? ResolveValue(string? value, IVariableSource variables) {
        if (value is null) return null;

        var resolved = VariableSubstitution.Resolve(value, variables);
        // An unset placeholder without a default stands for a value that is not declared: Cron or Every then names the
        // missing other one, as an attribute without it would.
        return string.IsNullOrWhiteSpace(resolved) ? null : resolved;
    }

    private static bool ReadEnabled(string? value, IVariableSource variables) {
        if (value is null) return true;

        var resolved = VariableSubstitution.Resolve(value, variables);
        // An unset placeholder without a default means enabled, as for [NodeTimer].
        if (string.IsNullOrWhiteSpace(resolved)) return true;

        return bool.TryParse(resolved.Trim(), out var enabled)
            ? enabled
            : throw new FormatException($"Enabled '{resolved}' is neither true nor false");
    }
}
