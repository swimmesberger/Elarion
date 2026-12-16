using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;

namespace Acme.TimeTracking;

/// <summary>
/// The TimeTracking packaged module: a person books time against a target the application supplies, optionally on a
/// task of that target. Its contract lives in <c>Acme.TimeTracking.Contract</c>; this assembly holds the rest, and only
/// this class is public (ELMOD011): everything else registers through the module's generated services class.
/// </summary>
/// <remarks>
/// The module owns the <c>time_tracking</c> schema, so its migrations are a stream of their own, with their own
/// history, <c>time_tracking.elarion_schema_history</c>; a host registers none of its scripts, referencing the
/// assembly is enough. It needs one thing from the application, the required port <c>IBookingTargets</c>, and
/// announces each booking with the integration event <c>TimeBooked</c>.
/// <para>
/// It bundles its permissions into two permission sets, one per task a person does with it (ADR-0217): a host grants
/// them to its own roles, <c>ElarionPermissionSets.TimeTracking.BookTime</c> to the people who book time and
/// <c>ElarionPermissionSets.TimeTracking.PlanTasks</c> to those who plan the tasks, and never needs to know the
/// module's operations.
/// </para>
/// </remarks>
[AppModule("TimeTracking", Schema = "time_tracking")]
[PermissionSet("bookTime", "Book time",
    Description = "Book time against the application's targets and see your entries.",
    Permissions = ["timeTracking.book", "timeTracking.listEntries", "timeTracking.listTasks", "timeTracking.searchTargets"])]
[PermissionSet("planTasks", "Plan tasks",
    Description = "Add the tasks time is booked on.",
    Permissions = ["timeTracking.addTask", "timeTracking.listTasks"])]
public static partial class TimeTrackingModule;
