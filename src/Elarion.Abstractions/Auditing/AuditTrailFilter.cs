using System.ComponentModel;

namespace Elarion.Abstractions.Auditing;

/// <summary>
/// Which entries of the audit trail a read takes (<see cref="IAuditTrailReader"/>). Every part is optional, and the parts
/// narrow each other.
/// </summary>
/// <example>
/// <code>
/// new AuditTrailFilter { Resource = "invoices", ResourceId = invoice.Id };              // everything about one invoice
/// new AuditTrailFilter { UserId = person, Outcome = AuditOutcome.Denied };              // what a person was refused
/// new AuditTrailFilter { From = evening, Before = night, Action = "devices." };         // every operation on devices, then
/// </code>
/// </example>
public sealed record AuditTrailFilter {
    /// <summary>
    /// The entries of one resource type, as an entry names it (<c>invoices</c>). With <see cref="ResourceId"/> also the
    /// entries that name the record as their parent.
    /// </summary>
    [Description("The entries of one resource type, such as invoices. With resourceId also the entries that name the record as their parent.")]
    public string? Resource { get; init; }

    /// <summary>The entries of one record of <see cref="Resource"/>, and those that name it as their parent.</summary>
    [Description("The id of one record of the resource; needs resource.")]
    public string? ResourceId { get; init; }

    /// <summary>The entries of one person, by the id the host knows them under.</summary>
    [Description("The entries of one person, by their id.")]
    public string? UserId { get; init; }

    /// <summary>The entries from this time on.</summary>
    [Description("The entries from this time on.")]
    public DateTimeOffset? From { get; init; }

    /// <summary>The entries before this time.</summary>
    [Description("The entries before this time.")]
    public DateTimeOffset? Before { get; init; }

    /// <summary>
    /// The entries of one operation (<c>invoices.send</c>), or with a trailing dot those of every operation that begins with
    /// it (<c>invoices.</c>).
    /// </summary>
    [Description("The entries of one operation, such as invoices.send, or with a trailing dot of every operation that begins with it, such as invoices.")]
    public string? Action { get; init; }

    /// <summary>The entries with one outcome.</summary>
    [Description("The entries with one outcome: Succeeded, Failed or Denied.")]
    public AuditOutcome? Outcome { get; init; }

    /// <summary>The entries of one trace: of the call an error message names, and of the work it started.</summary>
    [Description("The entries of one trace, by the trace id an error message names.")]
    public string? TraceId { get; init; }

    /// <summary>
    /// Whether a list also holds the entries that reading the audit trail made. It leaves them out unless this is set or the
    /// filter names them (<see cref="Action"/> or <see cref="Resource"/> <c>auditTrail</c>), and
    /// <see cref="AuditTrailPage.ReadsLeftOut"/> says so. A read that was refused is never left out.
    /// </summary>
    [Description("Whether the list also holds the entries that reading the audit trail made; it leaves them out otherwise.")]
    public bool? IncludeReads { get; init; }
}
