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
/// </remarks>
[AppModule("TimeTracking", Schema = "time_tracking")]
public static partial class TimeTrackingModule;
