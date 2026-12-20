using Acme.TimeTracking.Contract;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Messaging;
using Elarion.Sql;

namespace Acme.TimeTracking.Handlers;

/// <summary>
/// Books time of the caller against a target the application knows (the module's required port), optionally on a task
/// of that target, and records <see cref="TimeBooked"/> in the same unit of work: the event commits with the entry, or
/// not at all. Requires the permission <c>timeTracking.book</c>, its own name (ADR-0141).
/// </summary>
[Operation("timeTracking.book")]
internal sealed class BookTime(
    ISqlSession db,
    ICurrentUser user,
    IBookingTargets targets,
    IIntegrationEventBus integrationEvents,
    TimeProvider clock
) : IHandler<BookTimeCommand, Result<TimeEntry, TargetUnknown, TaskUnknown>> {
    public async ValueTask<Result<TimeEntry, TargetUnknown, TaskUnknown>> HandleAsync(BookTimeCommand command,
        CancellationToken ct) {
        if (command.Day == default)
            return AppError.Validation("A day is required.",
                new Dictionary<string, string[]> { ["day"] = ["A day is required."] });

        if (await targets.FindAsync(command.TargetId, ct) is not { } target) return new TargetUnknown(command.TargetId);

        string? taskName = null;
        if (command.TaskId is { } taskId) {
            var task = await db.FindAsync(TaskRow.ByKey(taskId), ct);
            if (task is null || task.TargetId != target.Id) return new TaskUnknown(taskId);
            taskName = task.Name;
        }

        var entry = await db.InsertAsync(new EntryRow {
            Person = user.UserId,
            TargetId = target.Id,
            TargetName = target.Name,
            TaskId = command.TaskId,
            Day = command.Day,
            Minutes = command.Minutes,
            Note = string.IsNullOrWhiteSpace(command.Note) ? null : command.Note.Trim(),
            BookedAt = clock.GetUtcNow()
        }, ct);

        await integrationEvents.PublishAsync(
            new TimeBooked(entry.Id, entry.Person, entry.TargetId, entry.Day, entry.Minutes), ct);

        return new TimeEntry(entry.Id, entry.TargetId, entry.TargetName, entry.TaskId, taskName, entry.Day,
            entry.Minutes, entry.Note);
    }
}
