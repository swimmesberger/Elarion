using Elarion.Abstractions.Messaging;

namespace Acme.TimeTracking.Contract;

/// <summary>
/// Announced when time is booked: an integration event, recorded with the booking and delivered after it commits,
/// through the outbox. Other modules react to it without calling the module; delivery is at least once, so a consumer
/// keys its work on <paramref name="EntryId"/>.
/// </summary>
/// <param name="EntryId">The booked entry.</param>
/// <param name="Person">Who booked it, the caller's user id.</param>
/// <param name="TargetId">The target it was booked against, as the application's <see cref="IBookingTargets"/> names it.</param>
/// <param name="Day">The day the time was spent.</param>
/// <param name="Minutes">How long, in whole minutes.</param>
public sealed record TimeBooked(long EntryId, string Person, string TargetId, DateOnly Day, int Minutes) : IIntegrationEvent;
