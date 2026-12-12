using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions;
using Elarion.Abstractions.Modules;

namespace Acme.TimeTracking.Contract;

/// <summary>Something time is booked against: a client, a project, a ticket, whatever the application supplies.</summary>
/// <param name="Id">The target's id, as the application writes it.</param>
/// <param name="Name">What the person sees.</param>
public sealed record BookingTarget(string Id, string Name);

/// <summary>
/// What time can be booked against. The module requires it and does not implement it: the application knows its
/// targets, so the application implements it, exactly once, and does not start without it (ADR-0153). A target's id is
/// a string, so the module knows no key type of an application.
/// </summary>
[RequiredPort]
public interface IBookingTargets {
    /// <summary>The targets the caller may book against whose names match <paramref name="text"/>, at most
    /// <paramref name="limit"/>; the first ones when <paramref name="text"/> is <see langword="null"/>.</summary>
    /// <param name="text">What the person typed.</param>
    /// <param name="limit">How many to return at most.</param>
    /// <param name="cancellationToken">Cancels the search.</param>
    ValueTask<IReadOnlyList<BookingTarget>> SearchAsync(string? text, int limit, CancellationToken cancellationToken);

    /// <summary>The target with the id, when the caller may book against it.</summary>
    /// <param name="id">The target's id.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    ValueTask<BookingTarget?> FindAsync(string id, CancellationToken cancellationToken);
}

/// <summary>The targets whose names match a search, for a picker (<c>timeTracking.searchTargets</c>).</summary>
/// <param name="Search">What the person typed; the first targets when omitted or blank.</param>
public sealed record SearchTargetsQuery([property: MaxLength(200)] string? Search = null) : IQuery;

/// <summary>The targets a search found.</summary>
/// <param name="Targets">At most twenty targets.</param>
public sealed record TargetList(IReadOnlyList<BookingTarget> Targets);
