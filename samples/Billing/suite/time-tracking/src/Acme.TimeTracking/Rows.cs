using Acme.TimeTracking.Contract;
using Elarion.Sql;

namespace Acme.TimeTracking;

/// <summary>A row of <c>tasks</c>. The unique index on the target and the name answers <see cref="TaskNameTaken"/>.</summary>
[SqlRecord("time_tracking.tasks")]
[SqlUnique("ux_tasks_target_name", typeof(TaskNameTaken))]
internal sealed partial record TaskRow {
    [SqlKey] [SqlGenerated] public long Id { get; init; }

    public required string TargetId { get; init; }

    public required string Name { get; init; }

    public TimeTask ToTask() => new(Id, TargetId, Name);
}

/// <summary>A row of <c>entries</c>.</summary>
[SqlRecord("time_tracking.entries")]
internal sealed partial record EntryRow {
    [SqlKey] [SqlGenerated] public long Id { get; init; }

    public required string Person { get; init; }

    public required string TargetId { get; init; }

    public required string TargetName { get; init; }

    public long? TaskId { get; init; }

    public required DateOnly Day { get; init; }

    public required int Minutes { get; init; }

    public string? Note { get; init; }

    public required DateTimeOffset BookedAt { get; init; }
}

/// <summary>A row of the view <c>entry_list</c>: an entry with its task's name, as a list shows it.</summary>
[SqlRecord("time_tracking.entry_list")]
internal sealed partial record EntryListRow {
    public required long Id { get; init; }

    public required string Person { get; init; }

    public required string TargetId { get; init; }

    public required string TargetName { get; init; }

    public long? TaskId { get; init; }

    public string? TaskName { get; init; }

    public required DateOnly Day { get; init; }

    public required int Minutes { get; init; }

    public string? Note { get; init; }

    public required DateTimeOffset BookedAt { get; init; }

    public TimeEntry ToEntry() => new(Id, TargetId, TargetName, TaskId, TaskName, Day, Minutes, Note);
}
