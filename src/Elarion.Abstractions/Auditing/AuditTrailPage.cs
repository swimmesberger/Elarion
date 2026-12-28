namespace Elarion.Abstractions.Auditing;

/// <summary>A page of the audit trail, newest first.</summary>
public sealed record AuditTrailPage {
    /// <summary>The entries of the page, newest first.</summary>
    public required IReadOnlyList<AuditTrailItem> Items { get; init; }

    /// <summary>The cursor of the page's first entry, to read the page before it.</summary>
    public string? StartCursor { get; init; }

    /// <summary>The cursor of the page's last entry, to read the page after it.</summary>
    public string? EndCursor { get; init; }

    /// <summary>Whether older entries follow this page.</summary>
    public bool HasNext { get; init; }

    /// <summary>Whether newer entries precede this page.</summary>
    public bool HasPrevious { get; init; }

    /// <summary>
    /// From when on the list looked: the filter's own time, or thirty days back where the filter names neither a time from
    /// which to look, nor one record, a person or a trace. <see langword="null"/> says that it looked at the whole trail.
    /// </summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Whether the list left out entries that reading the audit trail makes (<see cref="AuditTrailFilter.IncludeReads"/>).</summary>
    public required bool ReadsLeftOut { get; init; }
}
