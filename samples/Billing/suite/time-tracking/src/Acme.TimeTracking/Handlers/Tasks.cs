using Acme.TimeTracking.Contract;
using Elarion.Abstractions;
using Elarion.Sql;

namespace Acme.TimeTracking.Handlers;

/// <summary>Adds a task to a target the application knows. Requires <c>timeTracking.addTask</c>.</summary>
[Operation("timeTracking.addTask")]
internal sealed class AddTask(ISqlSession db, IBookingTargets targets)
    : IHandler<AddTaskCommand, Result<TimeTask, TargetUnknown, TaskNameTaken>> {
    public async ValueTask<Result<TimeTask, TargetUnknown, TaskNameTaken>> HandleAsync(AddTaskCommand command,
        CancellationToken ct) {
        if (await targets.FindAsync(command.TargetId, ct) is not { } target) return new TargetUnknown(command.TargetId);

        var inserted = await db.InsertAsync(new TaskRow { TargetId = target.Id, Name = command.Name.Trim() }, ct);
        return inserted switch {
            TaskRow task => task.ToTask(),
            TaskNameTaken taken => taken, // ux_tasks_target_name; the savepoint keeps the transaction going
            AppError error => error
        };
    }
}

/// <summary>The tasks of a target, by name. Requires <c>timeTracking.listTasks</c>.</summary>
[Operation("timeTracking.listTasks")]
internal sealed partial class ListTasks(ISqlSession db) : IHandler<ListTasksQuery, Result<TaskList>> {
    public async ValueTask<Result<TaskList>> HandleAsync(ListTasksQuery query, CancellationToken ct) {
        var tasks = await OfTargetAsync(db, query.TargetId, ct);
        return new TaskList(tasks.ConvertAll(static task => task.ToTask()));
    }

    [SqlQuery("SELECT id, target_id, name FROM time_tracking.tasks WHERE target_id = @targetId ORDER BY name")]
    private static partial Task<List<TaskRow>> OfTargetAsync(ISqlStatementSession db, string targetId,
        CancellationToken ct);
}

/// <summary>
/// The targets whose names match a search, for the target picker: the module's UI calls only the module's operations,
/// so it asks this one, which asks the application's port. Requires <c>timeTracking.searchTargets</c>.
/// </summary>
[Operation("timeTracking.searchTargets")]
internal sealed class SearchTargets(IBookingTargets targets) : IHandler<SearchTargetsQuery, Result<TargetList>> {
    private const int Limit = 20;

    public async ValueTask<Result<TargetList>> HandleAsync(SearchTargetsQuery query, CancellationToken ct) {
        var text = string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim();
        return new TargetList(await targets.SearchAsync(text, Limit, ct));
    }
}
