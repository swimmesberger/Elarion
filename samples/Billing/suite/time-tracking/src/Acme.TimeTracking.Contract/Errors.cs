using Elarion.Abstractions;

namespace Acme.TimeTracking.Contract;

/// <summary>The application's <see cref="IBookingTargets"/> knows no target with the id, or not for the caller.</summary>
/// <param name="TargetId">The unknown target.</param>
[DeclaredError("time_tracking.target_unknown", ErrorKind.NotFound, Message = "Time cannot be booked against this target.")]
public sealed partial record TargetUnknown(string TargetId);

/// <summary>The target has no task with the id.</summary>
/// <param name="TaskId">The unknown task.</param>
[DeclaredError("time_tracking.task_unknown", ErrorKind.NotFound, Message = "The target has no such task.")]
public sealed partial record TaskUnknown(long TaskId);

/// <summary>The target already has a task of that name.</summary>
/// <param name="Name">The name.</param>
[DeclaredError("time_tracking.task_name_taken", ErrorKind.Conflict, Message = "The target already has a task of this name.")]
public sealed partial record TaskNameTaken(string Name);
