using System.ComponentModel;
using System.Globalization;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Modules;

namespace Elarion.Jobs.Operations;

/// <summary>
/// The Jobs module (spec 0082): the operations an operator, a script, a page and an agent's MCP client call to look at
/// and operate the application's durable jobs, queues, schedules and dead messages. A host that references <c>Elarion.Jobs</c> and names a SQL
/// database composes it; each operation requires the permission of its own name, which no role holds until the host
/// grants it, alone or through the sets <c>jobs:read</c> and <c>jobs:operate</c>
/// (<c>ElarionPermissionSets.Jobs.Read</c>, <c>ElarionPermissionSets.Jobs.Operate</c>).
/// </summary>
/// <remarks>
/// <para>
/// The operations are on the operation wire, over connections and on MCP; never an agent's own tool. They see what
/// <see cref="IJobs"/> and <see cref="ISchedules"/> see for the caller: in a tenant that tenant's jobs, in no tenant or the
/// system scope every job of the store, which under a store per tenant is the tenant catalog's. A queue's pause is the
/// store's, as a schedule is; in a store that several tenants share only a caller in no tenant or the system scope pauses
/// or resumes a queue, since it holds the jobs of every tenant, and pauses, resumes or runs a schedule, since its job runs
/// in no tenant. The schedules stay readable in a tenant.
/// </para>
/// <para>
/// A host that references <c>Elarion.Workflows</c> as well has the operations on workflow runs (spec 0083, FR-042):
/// <c>workflows.runs.list</c>, <c>.get</c>, <c>.cancel</c>, <c>.retryFrom</c>, <c>.acceptChange</c> and <c>.signal</c>.
/// That package carries them as a part of this module, so they are switched with it, and the sets <c>jobs:read</c> and
/// <c>jobs:operate</c> hold their permissions.
/// </para>
/// <para>
/// A host switches the module off as one unit by naming it switchable (<c>[assembly: SwitchableModules("Jobs")]</c>) and
/// setting <c>Modules:Jobs:Enabled</c> to <see langword="false"/>: the operations are gone, and jobs, schedules,
/// <see cref="IJobs"/> and <see cref="ISchedules"/> work as before. In a host with an audit trail every operation that
/// changes something is recorded with the caller, the operation and the job, the queue, the schedule or the filter it
/// named; a
/// host without one is not refused for it.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// builder.AddElarion(elarion =&gt; elarion.UseAuthorization(grants =&gt; grants
///     .Grant("support", ElarionPermissionSets.Jobs.Read)
///     .Grant("operator", ElarionPermissionSets.Jobs.Operate)));
/// </code>
/// </example>
[AppModule("Jobs")]
// The operations on workflow runs (spec 0083, FR-042) are a part of this module that Elarion.Workflows carries: a host
// that references both packages has them, switched with the module. The module's sets hold their permissions, so one
// grant covers jobs and runs; the part's handlers require them, and the module declares them here, where its sets are.
[DeclarePermission("workflows.runs", "list")]
[DeclarePermission("workflows.runs", "get")]
[DeclarePermission("workflows.runs", "cancel")]
[DeclarePermission("workflows.runs", "retryFrom")]
[DeclarePermission("workflows.runs", "acceptChange")]
[DeclarePermission("workflows.runs", "signal")]
[PermissionSet("read", "Look at jobs",
    Description = "List the jobs, the queues, the schedules, the dead messages and the workflow runs, read one job with its "
                  + "stored command, one dead message with its body, and one run with its steps. Changes nothing.",
    Permissions = [
        JobsModule.List, JobsModule.Get, JobsModule.ListQueues, JobsModule.ListSchedules, JobsModule.ListDeadMessages,
        JobsModule.GetDeadMessage, JobsModule.ListRuns, JobsModule.GetRun
    ])]
[PermissionSet("operate", "Operate jobs",
    Description = "Look at the jobs, the queues, the schedules, the dead messages and the workflow runs, retry and cancel "
                  + "jobs one at a time or by a filter, pause and resume queues, pause, resume and run schedules, send dead "
                  + "messages again or remove them, and cancel, signal and repair workflow runs.",
    Permissions = [
        JobsModule.List, JobsModule.Get, JobsModule.Retry, JobsModule.Cancel, JobsModule.RetryMany,
        JobsModule.CancelMany, JobsModule.ListQueues, JobsModule.PauseQueue, JobsModule.ResumeQueue,
        JobsModule.ListSchedules, JobsModule.PauseSchedule, JobsModule.ResumeSchedule, JobsModule.RunScheduleNow,
        JobsModule.ListDeadMessages, JobsModule.GetDeadMessage, JobsModule.RetryDeadMessage, JobsModule.RemoveDeadMessage,
        JobsModule.RetryManyDeadMessages,
        JobsModule.ListRuns, JobsModule.GetRun, JobsModule.CancelRun, JobsModule.RetryRunFrom, JobsModule.AcceptRunChange,
        JobsModule.SignalRun
    ])]
public static partial class JobsModule {
    /// <summary>
    /// The most jobs one call of <c>jobs.retryMany</c> or <c>jobs.cancelMany</c>, and the most messages one of
    /// <c>jobs.deadMessages.retryMany</c>, changes: 1,000. The answer says whether
    /// more match; the caller calls again, with the answer's <see cref="RetriedJobs.Next"/> or
    /// <see cref="CancelledJobs.Next"/> to go on after the jobs it looked at.
    /// </summary>
    public const int MaxJobsPerChange = 1_000;

    /// <summary>The largest page <c>jobs.list</c> answers: 100 jobs. A larger <see cref="ListJobs.Size"/> is clamped to it.</summary>
    public const int MaxPageSize = 100;

    /// <summary>The operation <c>jobs.list</c>, and its permission.</summary>
    public const string List = "jobs.list";

    /// <summary>The operation <c>jobs.get</c>, and its permission.</summary>
    public const string Get = "jobs.get";

    /// <summary>The operation <c>jobs.retry</c>, and its permission.</summary>
    public const string Retry = "jobs.retry";

    /// <summary>The operation <c>jobs.cancel</c>, and its permission.</summary>
    public const string Cancel = "jobs.cancel";

    /// <summary>The operation <c>jobs.retryMany</c>, and its permission.</summary>
    public const string RetryMany = "jobs.retryMany";

    /// <summary>The operation <c>jobs.cancelMany</c>, and its permission.</summary>
    public const string CancelMany = "jobs.cancelMany";

    /// <summary>The operation <c>jobs.queues.list</c>, and its permission.</summary>
    public const string ListQueues = "jobs.queues.list";

    /// <summary>The operation <c>jobs.queues.pause</c>, and its permission.</summary>
    public const string PauseQueue = "jobs.queues.pause";

    /// <summary>The operation <c>jobs.queues.resume</c>, and its permission.</summary>
    public const string ResumeQueue = "jobs.queues.resume";

    /// <summary>The operation <c>jobs.schedules.list</c>, and its permission.</summary>
    public const string ListSchedules = "jobs.schedules.list";

    /// <summary>The operation <c>jobs.schedules.pause</c>, and its permission.</summary>
    public const string PauseSchedule = "jobs.schedules.pause";

    /// <summary>The operation <c>jobs.schedules.resume</c>, and its permission.</summary>
    public const string ResumeSchedule = "jobs.schedules.resume";

    /// <summary>The operation <c>jobs.schedules.runNow</c>, and its permission.</summary>
    public const string RunScheduleNow = "jobs.schedules.runNow";

    /// <summary>
    /// The operation <c>jobs.deadMessages.list</c>, and its permission: the messages of the queues that are no job's and failed
    /// for good (spec 0122).
    /// </summary>
    public const string ListDeadMessages = "jobs.deadMessages.list";

    /// <summary>The operation <c>jobs.deadMessages.get</c>, and its permission: one dead message with its body.</summary>
    public const string GetDeadMessage = "jobs.deadMessages.get";

    /// <summary>The operation <c>jobs.deadMessages.retry</c>, and its permission.</summary>
    public const string RetryDeadMessage = "jobs.deadMessages.retry";

    /// <summary>The operation <c>jobs.deadMessages.remove</c>, and its permission.</summary>
    public const string RemoveDeadMessage = "jobs.deadMessages.remove";

    /// <summary>The operation <c>jobs.deadMessages.retryMany</c>, and its permission.</summary>
    public const string RetryManyDeadMessages = "jobs.deadMessages.retryMany";

    /// <summary>
    /// The operation <c>workflows.runs.list</c> and its permission: the workflow runs, a page at a time (spec 0083,
    /// FR-042). The operations on runs exist on a host that references <c>Elarion.Workflows</c>, which carries them as a
    /// part of this module; their permissions are declared here, so the module's sets hold them.
    /// </summary>
    public const string ListRuns = "workflows.runs.list";

    /// <summary>The operation <c>workflows.runs.get</c>, and its permission: one workflow run with its steps.</summary>
    public const string GetRun = "workflows.runs.get";

    /// <summary>The operation <c>workflows.runs.cancel</c>, and its permission: cancel a workflow run, with or without undo.</summary>
    public const string CancelRun = "workflows.runs.cancel";

    /// <summary>The operation <c>workflows.runs.retryFrom</c>, and its permission: run a workflow run again from a step.</summary>
    public const string RetryRunFrom = "workflows.runs.retryFrom";

    /// <summary>
    /// The operation <c>workflows.runs.acceptChange</c>, and its permission: let a stalled workflow run go on with the new
    /// code from its first step that does not fit.
    /// </summary>
    public const string AcceptRunChange = "workflows.runs.acceptChange";

    /// <summary>The operation <c>workflows.runs.signal</c>, and its permission: send a signal to a workflow run.</summary>
    public const string SignalRun = "workflows.runs.signal";

    /// <summary>The transports of the module's operations: the operation wire, connections and MCP; never an agent's tool.</summary>
    internal const OperationTransports Transports = OperationTransports.Rpc | OperationTransports.Connection | OperationTransports.Mcp;

    // The longest schedule or queue name the store keeps, and the longest pause note an operator may write.
    internal const int MaxNameLength = 128;
    internal const int MaxNoteLength = 1_000;
}

/// <summary>The error codes of the Jobs module's operations.</summary>
public static class JobsErrors {
    /// <summary>No job has the id, or, called in a tenant, the job is one of another tenant or of none.</summary>
    public const string NotFound = "jobs.not_found";

    /// <summary>No dead message has the id: it is not dead, belongs to a job, or is none the caller sees.</summary>
    public const string DeadMessageNotFound = "jobs.dead_message_not_found";

    /// <summary>A change by filter names no part of the filter: it would change every job of the store.</summary>
    public const string EmptyFilter = "jobs.empty_filter";

    /// <summary>A cursor that this list or this change did not answer.</summary>
    public const string MalformedCursor = "jobs.malformed_cursor";

    /// <summary>No composed job of the name has a schedule.</summary>
    public const string ScheduleNotFound = "jobs.schedule_not_found";

    /// <summary>A schedule's or a queue's name that is empty or too long, or a pause note that is too long.</summary>
    public const string InvalidRequest = "jobs.invalid_request";

    /// <summary>
    /// A change that holds for the whole application, asked by a caller whose scope is narrower: a queue's pause and a
    /// schedule are the store's, not one caller's. It happens only on a host whose tenants share one store, for a caller in
    /// a tenant, who repeats the call in no tenant or in the system scope. Under a store per tenant each store has its own
    /// pauses and schedules, and nothing is refused.
    /// </summary>
    public const string ApplicationWide = "jobs.application_wide";
}

/// <summary>
/// Which jobs a list or a change by filter takes. Every part is optional, and the parts narrow each other; the times
/// are compared in UTC, each range from its first time, inclusive, to its second, exclusive.
/// </summary>
public sealed record JobFilter {
    /// <summary>The jobs of one name; a job's current name finds its jobs stored under a former name too.</summary>
    [Description("The jobs of one name, such as invoices.sendEmail.")]
    public string? Name { get; init; }

    /// <summary>The jobs of one queue.</summary>
    [Description("The jobs of one queue.")]
    public string? Queue { get; init; }

    /// <summary>The jobs in one state.</summary>
    [Description("The jobs in one state.")]
    public JobState? State { get; init; }

    /// <summary>The jobs of one key (<c>scope:value</c>, or the scope alone).</summary>
    [Description("The jobs of one key, as the job stores it: scope:value, or the scope alone.")]
    public string? Key { get; init; }

    /// <summary>The jobs enqueued at or after this time.</summary>
    [Description("The jobs enqueued at or after this time.")]
    public DateTimeOffset? EnqueuedFrom { get; init; }

    /// <summary>The jobs enqueued before this time.</summary>
    [Description("The jobs enqueued before this time.")]
    public DateTimeOffset? EnqueuedBefore { get; init; }

    /// <summary>The jobs that ended at or after this time.</summary>
    [Description("The jobs that ended at or after this time.")]
    public DateTimeOffset? EndedFrom { get; init; }

    /// <summary>The jobs that ended before this time.</summary>
    [Description("The jobs that ended before this time.")]
    public DateTimeOffset? EndedBefore { get; init; }

    /// <summary>Whether no part is set: a filter that takes every job.</summary>
    internal bool IsEmpty => Name is null && Queue is null && State is null && Key is null && EnqueuedFrom is null
                             && EnqueuedBefore is null && EndedFrom is null && EndedBefore is null;

    // The parts a change by filter names, for its audit record (FR-006).
    internal void AddTo(IAuditScope audit) {
        if (!audit.IsActive) return;

        if (Name is not null) audit.AddDetail("filter.name", Name);
        if (Queue is not null) audit.AddDetail("filter.queue", Queue);
        if (State is { } state) audit.AddDetail("filter.state", state.ToString());
        if (Key is not null) audit.AddDetail("filter.key", Key);
        if (EnqueuedFrom is { } enqueuedFrom) audit.AddDetail("filter.enqueuedFrom", Time(enqueuedFrom));
        if (EnqueuedBefore is { } enqueuedBefore) audit.AddDetail("filter.enqueuedBefore", Time(enqueuedBefore));
        if (EndedFrom is { } endedFrom) audit.AddDetail("filter.endedFrom", Time(endedFrom));
        if (EndedBefore is { } endedBefore) audit.AddDetail("filter.endedBefore", Time(endedBefore));
    }

    private static string Time(DateTimeOffset time) {
        return time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    }
}
