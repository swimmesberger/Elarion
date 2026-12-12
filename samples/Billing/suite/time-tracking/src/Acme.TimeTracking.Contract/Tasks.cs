using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions;

namespace Acme.TimeTracking.Contract;

/// <summary>A task of a target, which entries of that target may name.</summary>
/// <param name="Id">The task's id.</param>
/// <param name="TargetId">The target it belongs to.</param>
/// <param name="Name">What it is called.</param>
public sealed record TimeTask(long Id, string TargetId, string Name);

/// <summary>Adds a task to a target (<c>timeTracking.addTask</c>).</summary>
public sealed record AddTaskCommand : ICommand {
    /// <summary>The target the task belongs to.</summary>
    [MaxLength(200)]
    public required string TargetId { get; init; }

    /// <summary>What the task is called, unique within its target.</summary>
    [Length(1, 100)]
    public required string Name { get; init; }
}

/// <summary>The tasks of a target, by name (<c>timeTracking.listTasks</c>).</summary>
/// <param name="TargetId">The target.</param>
public sealed record ListTasksQuery([property: MaxLength(200)] string TargetId) : IQuery;

/// <summary>The tasks of a target.</summary>
/// <param name="Tasks">The tasks, by name.</param>
public sealed record TaskList(IReadOnlyList<TimeTask> Tasks);
