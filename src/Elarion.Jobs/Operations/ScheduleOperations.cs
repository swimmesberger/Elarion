using System.ComponentModel;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Jobs;

namespace Elarion.Jobs.Operations;

/// <summary>Lists the schedules.</summary>
public sealed record ListSchedules : IQuery;

/// <summary>The schedules of the composed modules, by name.</summary>
public sealed record ScheduleList {
    /// <summary>Each schedule with its definition, next time, last job and pause.</summary>
    public required IReadOnlyList<ScheduleInfo> Schedules { get; init; }
}

/// <summary>Lists the schedules with their definition, next time, last job and pause: what <see cref="ISchedules.ListAsync"/> answers.</summary>
/// <remarks>
/// It asks nobody for <see cref="JobsModule.AllTenants"/>: a schedule is the application's, and in a tenant the list answers the same.
/// </remarks>
[Operation(JobsModule.ListSchedules, Transports = JobsModule.Transports)]
[Description("Lists the schedules of the application with their definition, next time, last job and pause.")]
internal sealed class ListSchedulesHandler(ISchedules schedules) : IHandler<ListSchedules, Result<ScheduleList>> {
    /// <inheritdoc />
    public async ValueTask<Result<ScheduleList>> HandleAsync(ListSchedules query, CancellationToken ct) {
        return new ScheduleList { Schedules = await schedules.ListAsync(ct).ConfigureAwait(false) };
    }
}

/// <summary>Pauses a schedule.</summary>
public sealed record PauseSchedule : ICommand {
    /// <summary>The job's name, its current or a former one.</summary>
    [Description("The name of the schedule's job, its current or a former one.")]
    public required string Name { get; init; }

    /// <summary>Why the schedule is paused, shown with it; <see langword="null"/> for none.</summary>
    [Description("Why the schedule is paused, shown with it; at most 1000 characters.")]
    public string? Note { get; init; }
}

/// <summary>
/// Stops a schedule from enqueueing its job on every node until <c>jobs.schedules.resume</c>, with a note: what
/// <see cref="ISchedules.PauseAsync"/> does. Pausing a paused schedule replaces its note and keeps the time of its first
/// pause. Answers the schedule as it is now.
/// </summary>
/// <remarks>
/// On a host with one database a schedule's job runs in no tenant: the schedule is the application's, not a tenant's, so
/// a caller in a tenant is refused there (<see cref="JobsErrors.ApplicationWide"/>), and pauses it in no tenant, with the
/// permission <see cref="JobsModule.AllTenants"/>, or in the system scope. Under a store per tenant a tenant pauses the schedule of
/// its own store.
/// </remarks>
[Operation(JobsModule.PauseSchedule, Transports = JobsModule.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Pauses a schedule on every node, with a note that says why, until it is resumed. A run in progress goes on.")]
[ProducesError(JobsErrors.ScheduleNotFound, ErrorKind.NotFound)]
[ProducesError(JobsErrors.InvalidRequest, ErrorKind.Validation)]
[ProducesError(JobsErrors.ApplicationWide, ErrorKind.Forbidden)]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class PauseScheduleHandler(ISchedules schedules, IAuditScope audit, IServiceProvider services)
    : IHandler<PauseSchedule, Result<ScheduleInfo>> {
    /// <inheritdoc />
    public async ValueTask<Result<ScheduleInfo>> HandleAsync(PauseSchedule command, CancellationToken ct) {
        if (Schedule.Refuse(command.Name, services) is { } refused) return refused;
        if (command.Note is { Length: > JobsModule.MaxNoteLength })
            return AppError.Validation($"A pause note has at most {JobsModule.MaxNoteLength} characters.",
                JobsErrors.InvalidRequest);

        audit.SetResourceId(command.Name);
        if (command.Note is not null) audit.AddDetail("note", command.Note);
        if (!await schedules.PauseAsync(command.Name, command.Note, ct).ConfigureAwait(false))
            return Schedule.NotFound(command.Name);

        return await Schedule.ReadAsync(schedules, command.Name, ct).ConfigureAwait(false);
    }
}

/// <summary>Resumes a paused schedule.</summary>
public sealed record ResumeSchedule : ICommand {
    /// <summary>The job's name, its current or a former one.</summary>
    [Description("The name of the schedule's job, its current or a former one.")]
    public required string Name { get; init; }
}

/// <summary>
/// Lets a paused schedule enqueue its job again from its next time on: what <see cref="ISchedules.ResumeAsync"/> does.
/// Answers the schedule as it is now. The same rule of tenants as <c>jobs.schedules.pause</c>: on a host with one
/// database a caller in a tenant is refused (<see cref="JobsErrors.ApplicationWide"/>).
/// </summary>
[Operation(JobsModule.ResumeSchedule, Transports = JobsModule.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Resumes a paused schedule from its next time on; the times that passed during the pause are not caught up.")]
[ProducesError(JobsErrors.ScheduleNotFound, ErrorKind.NotFound)]
[ProducesError(JobsErrors.InvalidRequest, ErrorKind.Validation)]
[ProducesError(JobsErrors.ApplicationWide, ErrorKind.Forbidden)]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class ResumeScheduleHandler(ISchedules schedules, IAuditScope audit, IServiceProvider services)
    : IHandler<ResumeSchedule, Result<ScheduleInfo>> {
    /// <inheritdoc />
    public async ValueTask<Result<ScheduleInfo>> HandleAsync(ResumeSchedule command, CancellationToken ct) {
        if (Schedule.Refuse(command.Name, services) is { } refused) return refused;

        audit.SetResourceId(command.Name);
        if (!await schedules.ResumeAsync(command.Name, ct).ConfigureAwait(false))
            return Schedule.NotFound(command.Name);

        return await Schedule.ReadAsync(schedules, command.Name, ct).ConfigureAwait(false);
    }
}

/// <summary>Enqueues a schedule's job now.</summary>
public sealed record RunScheduleNow : ICommand {
    /// <summary>The job's name, its current or a former one.</summary>
    [Description("The name of the schedule's job, its current or a former one.")]
    public required string Name { get; init; }
}

/// <summary>
/// Enqueues a schedule's job now, paused or not, and leaves the schedule's times as they are: what
/// <see cref="ISchedules.RunNowAsync"/> does. Answers the enqueue's job and outcome. The same rule of tenants as
/// <c>jobs.schedules.pause</c>: on a host with one database the job runs in no tenant, so a caller in a tenant is refused
/// (<see cref="JobsErrors.ApplicationWide"/>).
/// </summary>
[Operation(JobsModule.RunScheduleNow, Transports = JobsModule.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Enqueues a schedule's job now, paused or not, without changing the schedule's times.")]
[ProducesError(JobsErrors.ScheduleNotFound, ErrorKind.NotFound)]
[ProducesError(JobsErrors.InvalidRequest, ErrorKind.Validation)]
[ProducesError(JobsErrors.ApplicationWide, ErrorKind.Forbidden)]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class RunScheduleNowHandler(ISchedules schedules, IAuditScope audit, IServiceProvider services)
    : IHandler<RunScheduleNow, Result<EnqueuedJob>> {
    /// <inheritdoc />
    public async ValueTask<Result<EnqueuedJob>> HandleAsync(RunScheduleNow command, CancellationToken ct) {
        if (Schedule.Refuse(command.Name, services) is { } refused) return refused;

        audit.SetResourceId(command.Name);
        if (await schedules.RunNowAsync(command.Name, ct).ConfigureAwait(false) is not { } enqueued)
            return Schedule.NotFound(command.Name);

        audit.AddDetail("job", enqueued.Id.ToString());
        audit.AddDetail("outcome", enqueued.Outcome.ToString());
        return enqueued;
    }
}

// What the schedule operations share: the rules of tenants, the name's check, the answer of an unknown name and the read
// after a change.
internal static class Schedule {
    public static AppError? Refuse(string name, IServiceProvider services) {
        if (JobsModule.OutsideTenant(services) is { } outside) return outside;
        if (name.Length is 0 or > JobsModule.MaxNameLength)
            return AppError.Validation($"A schedule's name has 1 to {JobsModule.MaxNameLength} characters.",
                JobsErrors.InvalidRequest);

        return JobStores.CrossesTenants(services)
            ? AppError.Forbidden(
                $"The schedule of '{name}' is the application's: its job runs in no tenant, for every tenant of the store. "
                + $"Pause, resume or run it in no tenant, with the permission {JobsModule.AllTenants}, or in the system scope.",
                JobsErrors.ApplicationWide)
            : null;
    }

    public static AppError NotFound(string name) {
        return AppError.NotFound($"No job named '{name}' has a schedule.", JobsErrors.ScheduleNotFound);
    }

    // The schedule after the change, read in the same scope; it exists, since the change found it.
    public static async ValueTask<Result<ScheduleInfo>> ReadAsync(ISchedules schedules, string name, CancellationToken ct) {
        if (await schedules.GetAsync(name, ct).ConfigureAwait(false) is { } schedule) return schedule;

        return NotFound(name);
    }
}
