using Elarion.Sql;

namespace Elarion.Auditing.PostgreSql;

/// <summary>
/// One audit record (ADR-0045): a row of <c>elarion_audit_log</c>, the table the package's migration stream creates
/// (ADR-0145). The structured columns (action, user, resource, parent resource, outcome, time) are the searchable
/// surface — the classic "who changed what, filter by resource and user" query is an indexed <c>WHERE</c> over them —
/// while <see cref="Changes"/> and <see cref="Details"/> carry the display payload as canonical JSON.
/// </summary>
/// <remarks>
/// The framework inserts rows, reads them for <see cref="Elarion.Abstractions.Auditing.IAuditTrailReader"/> and, with
/// retention on, deletes old ones; sealing adds the number of its seal to a row. The columns are no contract: an
/// application reads the trail through the reader.
/// </remarks>
[SqlRecord("elarion_audit_log")]
internal sealed partial record AuditLogRow {
    /// <summary>Client-assigned id (Guid v7, time-ordered — ADR-0038).</summary>
    [SqlKey]
    public required Guid Id { get; init; }

    /// <summary>When the invocation completed.</summary>
    public required DateTimeOffset OccurredAtUtc { get; init; }

    /// <summary>The audited action (the handler's wire name, e.g. <c>"properties.update"</c>).</summary>
    public required string Action { get; init; }

    /// <summary>The owning module; <see langword="null"/> when the handler is unscoped.</summary>
    public string? Module { get; init; }

    /// <summary>The acting user's id; <see langword="null"/> for anonymous or system callers.</summary>
    public string? UserId { get; init; }

    /// <summary>The tenant the call was made in; <see langword="null"/> in no tenant, in the system scope, and on a record
    /// from before the trail kept it.</summary>
    public string? TenantId { get; init; }

    /// <summary>The resource type acted on (e.g. <c>"property"</c>).</summary>
    public string? ResourceType { get; init; }

    /// <summary>The resource id, invariant-formatted.</summary>
    public string? ResourceId { get; init; }

    /// <summary>The parent/aggregate resource type, so the record surfaces on the parent's audit view.</summary>
    public string? ParentResourceType { get; init; }

    /// <summary>The parent/aggregate resource id.</summary>
    public string? ParentResourceId { get; init; }

    /// <summary>The outcome name (<c>"Succeeded"</c>/<c>"Failed"</c>/<c>"Denied"</c>), stored as text for searchability.</summary>
    public required string Outcome { get; init; }

    /// <summary>The <c>ErrorKind</c> name for non-success outcomes; <see langword="null"/> on success.</summary>
    public string? ErrorKind { get; init; }

    /// <summary>The distributed-trace id current at recording time.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Field-level changes as a canonical-JSON array; <see langword="null"/> when none were captured.</summary>
    public string? Changes { get; init; }

    /// <summary>App-supplied details as a canonical-JSON object; <see langword="null"/> when none were added.</summary>
    public string? Details { get; init; }
}
