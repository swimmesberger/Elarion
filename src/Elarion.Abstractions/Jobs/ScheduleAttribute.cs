using Elarion.Abstractions.Scheduling;

namespace Elarion.Abstractions.Jobs;

/// <summary>
/// Starts this job by the clock, once for the whole application, however many nodes run. A run survives a crash, and one
/// run catches up after a downtime. To refresh what each process holds in memory, use <see cref="NodeTimerAttribute"/>.
/// </summary>
/// <remarks>
/// <para>
/// It goes beside <see cref="JobAttribute"/> on the job's handler (without it the build reports <c>ELJOB008</c>) and
/// enqueues the job's command, created without a value, at the times of <see cref="Cron"/> in <see cref="TimeZone"/>, or
/// every <see cref="Every"/>. Declare one of the two; both, neither, a value the build cannot read, an unknown time zone
/// or an interval under ten seconds is <c>ELJOB009</c>, and a command that cannot be created without a value is
/// <c>ELJOB010</c>.
/// </para>
/// <para>
/// What runs is the job, with everything a job has: its retries, its <see cref="JobKeyAttribute"/>, its history. Without
/// a <c>[JobKey]</c> the job's name is its key, so two of its runs never overlap, however they were enqueued. At most one
/// run of a schedule waits: a time that comes due while one waits is covered by it, and
/// <see cref="IJobContext.PlannedFor"/> names the latest time it covers. After a downtime the missed times lead to one
/// run. A local time that a clock change skips runs at the first valid time after it, unless the expression runs every
/// hour; one that it repeats runs once.
/// </para>
/// <para>
/// On a workflow class (<c>Elarion.Abstractions.Workflows.WorkflowAttribute</c>) whose input can be created without a
/// value, it starts a run by the same rules: the schedule enqueues a job named <c>{workflow}.schedule</c>, listed and
/// operated as any schedule, which starts a run with that name as its key, so no run starts while the last one is open.
/// An input that needs values is <c>ELWF014</c>.
/// </para>
/// <para>
/// Every value accepts a configuration placeholder, <c>${Key}</c> or <c>${Key:-default}</c>, read again while the
/// application runs; the host refuses to start with a configured value the build would have rejected. An operator lists,
/// pauses, resumes and runs a schedule now through <see cref="ISchedules"/>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Job("invoices.flagOverdue")]
/// [Schedule(Cron = "0 0 8 * * *", TimeZone = "Europe/Vienna")]
/// public sealed class FlagOverdue(…) : IHandler&lt;FlagOverdue.Command&gt; { … }
///
/// [Job("reports.refresh")]
/// [Schedule(Every = "${Reports:Interval:-15m}", Enabled = "${Reports:Enabled:-true}")]
/// public sealed class RefreshReports(…) : IHandler&lt;RefreshReports.Command&gt; { … }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class ScheduleAttribute : Attribute {
    /// <summary>
    /// A cron expression with five fields (minute precision) or six (second precision), such as <c>"0 0 8 * * *"</c> for
    /// eight o'clock every day, evaluated in <see cref="TimeZone"/>. Not together with <see cref="Every"/>.
    /// </summary>
    public string? Cron { get; init; }

    /// <summary>The time zone <see cref="Cron"/> is read in, such as <c>"Europe/Vienna"</c>; UTC when none is named.</summary>
    public string? TimeZone { get; init; }

    /// <summary>
    /// The interval between two runs, counted from the time the schedule last enqueued the job, across restarts and
    /// deployments: a time span (<c>"01:00:00"</c>) or a number with <c>s</c>, <c>m</c>, <c>h</c> or <c>d</c>
    /// (<c>"15m"</c>); at least ten seconds. Not together with <see cref="Cron"/>.
    /// </summary>
    public string? Every { get; init; }

    /// <summary>
    /// Whether the schedule enqueues the job: <c>"true"</c>, <c>"false"</c> or a placeholder. A placeholder that is not
    /// configured and has no default means enabled. A schedule that is switched on again does not catch up what it missed
    /// while it was off.
    /// </summary>
    public string? Enabled { get; init; }
}
