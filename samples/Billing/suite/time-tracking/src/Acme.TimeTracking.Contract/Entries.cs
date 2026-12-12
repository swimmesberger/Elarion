using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions;
using Elarion.Abstractions.Paging;

namespace Acme.TimeTracking.Contract;

/// <summary>Books time of the caller against a target (<c>timeTracking.book</c>).</summary>
public sealed record BookTimeCommand : ICommand {
    /// <summary>The target the time is booked against, as the application's <see cref="IBookingTargets"/> names it.</summary>
    [MaxLength(200)]
    public required string TargetId { get; init; }

    /// <summary>The day the time was spent.</summary>
    public required DateOnly Day { get; init; }

    /// <summary>How long, in whole minutes: at most a day.</summary>
    [Range(1, 1440)]
    public required int Minutes { get; init; }

    /// <summary>A task of the same target, when the time was spent on one.</summary>
    public long? TaskId { get; init; }

    /// <summary>What the time was spent on.</summary>
    [MaxLength(500)]
    public string? Note { get; init; }
}

/// <summary>A booked entry.</summary>
/// <param name="Id">The entry's id.</param>
/// <param name="TargetId">The target's id.</param>
/// <param name="TargetName">The target's name when the entry was booked.</param>
/// <param name="TaskId">The task, when there is one.</param>
/// <param name="TaskName">The task's name.</param>
/// <param name="Day">The day the time was spent.</param>
/// <param name="Minutes">How long, in whole minutes.</param>
/// <param name="Note">What the time was spent on.</param>
public sealed record TimeEntry(
    long Id,
    string TargetId,
    string TargetName,
    long? TaskId,
    string? TaskName,
    DateOnly Day,
    int Minutes,
    string? Note);

/// <summary>
/// The caller's entries, newest day first, a page at a time (<c>timeTracking.listEntries</c>). The sort keys are
/// <c>day</c>, <c>target</c> and <c>minutes</c>.
/// </summary>
public sealed record ListTimeEntriesQuery : IQuery, IOffsetPageRequest {
    /// <summary>Only the entries of this target; every target when omitted.</summary>
    public string? TargetId { get; init; }

    /// <inheritdoc />
    public int Page { get; init; } = 1;

    /// <inheritdoc />
    public int Size { get; init; } = 20;

    /// <inheritdoc />
    public string? Sort { get; init; }
}
