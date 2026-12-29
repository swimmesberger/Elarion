using System.ComponentModel;
using System.Globalization;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Modules;
using Elarion.AmbientTenant;

namespace Elarion.Jobs.Operations;

/// <summary>
/// The Jobs module (spec 0082): the operations an operator, a script, a page and an agent's MCP client call to look at
/// and operate the application's durable jobs, queues, schedules and dead messages. A host has it when it names it
/// (<c>[assembly: OptInModules("Jobs")]</c>, ADR-0317) and a SQL database; each operation requires the permission of its own
/// name, which no role holds until the host grants it, alone or through the sets <c>jobs:read</c> and <c>jobs:operate</c>
/// (<c>ElarionPermissionSets.Jobs.Read</c>, <c>ElarionPermissionSets.Jobs.Operate</c>).
/// </summary>
/// <remarks>
/// <para>
/// The operations are on the operation wire, over connections and on MCP; never an agent's own tool. They see what
/// <see cref="IJobs"/> and <see cref="ISchedules"/> see for the caller: in a tenant that tenant's jobs, in the system scope
/// every job of the store, which under a store per tenant is the tenant catalog's. A queue's pause is the
/// store's, as a schedule is; in a store that several tenants share a caller in a tenant does not pause
/// or resume a queue, since it holds the jobs of every tenant, nor pause, resume or run a schedule, since its job runs
/// in no tenant. The schedules stay readable by everybody who may list them.
/// </para>
/// <para>
/// In a host with tenants a caller who is in none needs the permission <see cref="AllTenants"/> beside that of the operation,
/// and with it sees and changes what the system scope does (ADR-0326). It is in the set <c>jobs:allTenants</c> alone, so
/// neither of the other two gives it. A host without tenants does not ask for it.
/// </para>
/// <para>
/// Without the module there are no operations, no permissions and no client event, and jobs, schedules,
/// <see cref="IJobs"/> and <see cref="ISchedules"/> work. In a host with an audit trail every operation that
/// changes something is recorded with the caller, the operation and the job, the queue, the schedule or the filter it
/// named; a
/// host without one is not refused for it.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [assembly: OptInModules("Jobs")]
///
/// builder.AddElarion(elarion =&gt; elarion.UseAuthorization(grants =&gt; grants
///     .Grant("support", ElarionPermissionSets.Jobs.Read)
///     .Grant("operator", ElarionPermissionSets.Jobs.Operate)));
///
/// // Only in a host with tenants, for the people who work for the whole application:
/// //  .Grant("operator", ElarionPermissionSets.Jobs.AllTenants)
/// </code>
/// </example>
[AppModule("Jobs", OptIn = true)]
[DeclarePermission("jobs", "allTenants")]
[PermissionSet("read", "Look at jobs",
    Description = "List the jobs, the queues, the schedules and the dead messages, read one job with its stored "
                  + "command and one dead message with its body. Changes nothing.",
    Permissions = [
        JobsModule.List, JobsModule.Get, JobsModule.ListQueues, JobsModule.ListSchedules, JobsModule.ListDeadMessages,
        JobsModule.GetDeadMessage
    ])]
[PermissionSet("operate", "Operate jobs",
    Description = "Look at the jobs, the queues, the schedules and the dead messages, retry and cancel jobs one at a "
                  + "time or by a filter, pause and resume queues, pause, resume and run schedules, and send dead messages "
                  + "again or remove them.",
    Permissions = [
        JobsModule.List, JobsModule.Get, JobsModule.Retry, JobsModule.Cancel, JobsModule.RetryMany,
        JobsModule.CancelMany, JobsModule.ListQueues, JobsModule.PauseQueue, JobsModule.ResumeQueue,
        JobsModule.ListSchedules, JobsModule.PauseSchedule, JobsModule.ResumeSchedule, JobsModule.RunScheduleNow,
        JobsModule.ListDeadMessages, JobsModule.GetDeadMessage, JobsModule.RetryDeadMessage, JobsModule.RemoveDeadMessage,
        JobsModule.RetryManyDeadMessages
    ])]
[PermissionSet("allTenants", "Reach the jobs of every tenant",
    Description = "For people who work for the whole application and not in a tenant, beside one of the other sets, which say "
                  + "whether they look or also change. Never for a role that people of a tenant have.",
    Permissions = [JobsModule.AllTenants])]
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

    /// <summary>
    /// The longest time a filter by <see cref="JobFilter.TraceId"/> names: 31 days. The store has no index of the traces, so
    /// such a filter reads the jobs of the time.
    /// </summary>
    public const int MaxTraceDays = 31;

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
    /// The permission to reach the jobs of every tenant, for a person who works for the whole application and is in no tenant.
    /// It goes beside the permission of an operation and allows none by itself. A caller in a tenant reaches that tenant's jobs,
    /// with or without it, and a host without tenants does not ask for it.
    /// </summary>
    /// <remarks>
    /// A person whose sign-in names no tenant, or two, is in no tenant as well, so a role that people of a tenant have must not
    /// hold it.
    /// </remarks>
    public const string AllTenants = "jobs.allTenants";

    /// <summary>The transports of the module's operations: the operation wire, connections and MCP; never an agent's tool.</summary>
    internal const OperationTransports Transports = OperationTransports.Rpc | OperationTransports.Connection | OperationTransports.Mcp;

    // The longest schedule or queue name the store keeps, and the longest pause note an operator may write.
    internal const int MaxNameLength = 128;
    internal const int MaxNoteLength = 1_000;

    /// <summary>
    /// Why the caller reaches no job, no queue and no dead message: they are in no tenant and may not reach those of all
    /// (FR-047); <see langword="null"/> for a caller who may.
    /// </summary>
    internal static AppError? OutsideTenant(IServiceProvider services) {
        return NoTenantCaller.Refuse(services, AllTenants, "see or change the jobs of all tenants", JobsErrors.TenantRequired);
    }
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

    /// <summary>
    /// A schedule's or a queue's name that is empty or too long, a pause note that is too long, or a filter by trace that is
    /// no trace id or names no time of at most <see cref="JobsModule.MaxTraceDays"/> days.
    /// </summary>
    public const string InvalidRequest = "jobs.invalid_request";

    /// <summary>
    /// A change that holds for the whole application, asked by a caller whose scope is narrower: a queue's pause and a
    /// schedule are the store's, not one caller's. It happens only on a host whose tenants share one store, for a caller in
    /// a tenant, who repeats the call in no tenant, with the permission <see cref="JobsModule.AllTenants"/>, or in the system
    /// scope. Under a store per tenant each store has its own pauses and schedules, and nothing is refused.
    /// </summary>
    public const string ApplicationWide = "jobs.application_wide";

    /// <summary>
    /// The host has tenants, the call is in none, and the caller does not hold <see cref="JobsModule.AllTenants"/>, with which
    /// a person reaches the jobs of every tenant. Repeat the call in a tenant.
    /// </summary>
    public const string TenantRequired = "jobs.tenant_required";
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

    /// <summary>
    /// The jobs enqueued in one trace, by its 32 hexadecimal digits: the reference an error message shows. Name
    /// <see cref="EnqueuedFrom"/> and <see cref="EnqueuedBefore"/> with it, at most <see cref="JobsModule.MaxTraceDays"/>
    /// days apart.
    /// </summary>
    [Description("The jobs enqueued in one trace, by its id of 32 hexadecimal digits; needs enqueuedFrom and enqueuedBefore, at most 31 days apart.")]
    public string? TraceId { get; init; }

    /// <summary>Whether no part is set: a filter that takes every job.</summary>
    internal bool IsEmpty => Name is null && Queue is null && State is null && Key is null && EnqueuedFrom is null
                             && EnqueuedBefore is null && EndedFrom is null && EndedBefore is null && TraceId is null;

    // A trace is looked for in a time (spec 0165, FR-016).
    internal AppError? Refusal() {
        if (TraceId is null) return null;
        if (JobTraces.Parse(TraceId) is null)
            return AppError.Validation("A trace id has 32 hexadecimal digits.", JobsErrors.InvalidRequest);

        return EnqueuedFrom is { } from && EnqueuedBefore is { } before && from < before
               && before - from <= TimeSpan.FromDays(JobsModule.MaxTraceDays)
            ? null
            : AppError.Validation(
                "A filter by trace names the time in which the jobs were enqueued: set enqueuedFrom and enqueuedBefore, at most "
                + $"{JobsModule.MaxTraceDays} days apart.", JobsErrors.InvalidRequest);
    }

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
        if (TraceId is not null) audit.AddDetail("filter.traceId", TraceId);
    }

    private static string Time(DateTimeOffset time) {
        return time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    }
}
