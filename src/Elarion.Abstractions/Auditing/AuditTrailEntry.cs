using System.Text.Json.Serialization;

namespace Elarion.Abstractions.Auditing;

/// <summary>
/// An entry of the audit trail as a list shows it: who did what to which record, when and with what outcome, and how many
/// changes the entry holds. The changed values and the details are in <see cref="AuditTrailEntry"/> alone, so that a person
/// may be shown the one without the other.
/// </summary>
public sealed record AuditTrailItem {
    /// <summary>The entry's id.</summary>
    public required Guid Id { get; init; }

    /// <summary>When the call completed.</summary>
    public required DateTimeOffset OccurredAt { get; init; }

    /// <summary>The operation, or the handler's name (<c>invoices.send</c>).</summary>
    public required string Action { get; init; }

    /// <summary>The module the handler belongs to.</summary>
    public string? Module { get; init; }

    /// <summary>The id of the person who called; <see langword="null"/> for an anonymous call and for the application's own work.</summary>
    public string? UserId { get; init; }

    /// <summary>
    /// The person's name, where the host has a people directory (<c>IPeopleDirectory</c>) that knows the id;
    /// <see langword="null"/> otherwise. It is the name of today, not the one at the time of the entry.
    /// </summary>
    public string? UserName { get; init; }

    /// <summary>The tenant the call was made in; <see langword="null"/> in no tenant and on an entry from before the trail kept it.</summary>
    public string? TenantId { get; init; }

    /// <summary>The type of the record the call acted on (<c>invoices</c>).</summary>
    public string? Resource { get; init; }

    /// <summary>The id of the record the call acted on.</summary>
    public string? ResourceId { get; init; }

    /// <summary>The type of the record the resource belongs to, where the handler named one.</summary>
    public string? ParentResource { get; init; }

    /// <summary>The id of the record the resource belongs to.</summary>
    public string? ParentResourceId { get; init; }

    /// <summary>Whether the call succeeded, failed or was refused.</summary>
    public required AuditOutcome Outcome { get; init; }

    /// <summary>The kind of the error, for a call that did not succeed (<c>Conflict</c>).</summary>
    public string? ErrorKind { get; init; }

    /// <summary>The id of the trace the call was part of.</summary>
    public string? TraceId { get; init; }

    /// <summary>
    /// How many changes the entry holds. Zero says that none were recorded, not that nothing changed: a handler adds them
    /// with <see cref="IAuditScope.AddChange(AuditChange)"/>.
    /// </summary>
    public required int ChangeCount { get; init; }
}

/// <summary>One entry of the audit trail with everything it holds, and whether its seal holds.</summary>
public sealed record AuditTrailEntry {
    /// <summary>The entry as a list shows it.</summary>
    public required AuditTrailItem Item { get; init; }

    /// <summary>The changes, each with the value before and after; empty when none were recorded.</summary>
    public required IReadOnlyList<AuditChange> Changes { get; init; }

    /// <summary>The details the handler and the transport added.</summary>
    public required IReadOnlyDictionary<string, string> Details { get; init; }

    /// <summary>
    /// Whether the stored changes or details cannot be read, because the entry was changed outside the application. Their text
    /// is then in <see cref="Details"/>, as <c>unreadable.changes</c> and <c>unreadable.details</c>.
    /// </summary>
    public bool Unreadable { get; init; }

    /// <summary>The state of the entry's seal.</summary>
    public required AuditTrailSeal Seal { get; init; }
}

/// <summary>Whether an entry of the audit trail is sealed, and whether the seal holds. Written to JSON by its member name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AuditSealState>))]
public enum AuditSealState {
    /// <summary>The host does not seal its audit trail: nothing shows whether the entry was changed.</summary>
    NotSealed,

    /// <summary>The entry waits for the next seal: nothing shows yet whether it was changed.</summary>
    Waiting,

    /// <summary>The seal holds: the entry, and every other of the same seal, is as it was when it was sealed.</summary>
    Holds,

    /// <summary>
    /// The seal does not hold: the entry or another of the same seal was changed, removed or added since, the seal itself was
    /// changed, or the host no longer has the key it was made with.
    /// </summary>
    Broken
}

/// <summary>The seal of an entry of the audit trail (ADR-0229).</summary>
/// <remarks>
/// It is the one seal of the entry that is checked. That no seal was removed is what the verification of the whole trail
/// answers (<see cref="IAuditTrailVerifier"/>).
/// </remarks>
public sealed record AuditTrailSeal {
    /// <summary>Whether there is a seal, and whether it holds.</summary>
    public required AuditSealState State { get; init; }

    /// <summary>The number of the seal; <see langword="null"/> where there is none.</summary>
    public long? Number { get; init; }

    /// <summary>When the seal was made; <see langword="null"/> where there is none.</summary>
    public DateTimeOffset? SealedAt { get; init; }

    /// <summary>
    /// Whether the seal says nothing about the tenant of its entries, because it was made before a seal covered it
    /// (ADR-0318).
    /// </summary>
    public bool TenantNotCovered { get; init; }
}
