using System.Diagnostics;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.MultiTenancy;

namespace Elarion.Auditing;

/// <summary>
/// The scoped <see cref="IAuditScope"/> implementation: one frame per audited handler invocation, pushed by
/// the outer audit decorator and drained into an <see cref="AuditRecord"/> by whichever decorator records the
/// outcome. Frames nest so a typed in-process call from one audited handler into another (same DI scope, e.g.
/// via <c>IHandlerSender</c> or a module facade) records two independent records.
/// </summary>
/// <remarks>
/// The lifecycle members (<see cref="Begin"/>/<see cref="End"/>/<see cref="BeginAttempt"/>/
/// <see cref="BuildRecord"/>/<see cref="MarkRecordPending"/>/<see cref="MarkRecorded"/>) are called by the
/// framework's audit decorators and the sink's durability callback — application code only ever uses the
/// <see cref="IAuditScope"/> surface. Not thread-safe: like the rest of the per-invocation pipeline state it
/// is written sequentially by one logical request.
/// </remarks>
/// <param name="timeProvider">The clock the records are stamped by; the system's by default.</param>
/// <param name="tenant">The tenant of the scope, which the records name; none in a host without tenants.</param>
public sealed class AuditScope(TimeProvider? timeProvider = null, ITenantContext? tenant = null) : IAuditScope {
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Stack<Frame> _frames = new();
    private Dictionary<string, string>? _callDetails;

    /// <inheritdoc />
    public bool IsActive => _frames.Count > 0;

    /// <summary>
    /// Whether the current invocation's record is already <b>durable</b>: written by the inner success
    /// recorder and, when it enlisted in the ambient transaction, committed with it. Only then does the outer
    /// decorator skip the detached failure record.
    /// </summary>
    public bool Recorded => _frames.TryPeek(out var frame) && frame.Recorded;

    /// <summary>
    /// Whether the current invocation's success record is enlisted in the ambient transaction and awaiting
    /// durability. The sink's durability callback (the EF transaction interceptor) promotes it to
    /// <see cref="Recorded"/> once the commit succeeds.
    /// </summary>
    public bool RecordPending => _frames.TryPeek(out var frame) && frame.RecordPending;

    /// <summary>Opens a frame for one audited handler invocation. Called by the outer audit decorator.</summary>
    public void Begin(string action, string? module, string? userId, string? defaultResourceType) {
        _frames.Push(new Frame {
            Action = action,
            Module = module,
            UserId = userId,
            DefaultResourceType = defaultResourceType
        });
    }

    /// <summary>Closes the current frame. Called by the outer audit decorator, always (finally).</summary>
    public void End() {
        _frames.TryPop(out _);
    }

    /// <summary>
    /// Resets the current frame's accumulated changes, details, and resource for a fresh handler attempt.
    /// Called by the inner audit decorator before each attempt: resilience retries re-enter it, and a record
    /// must never mix a rolled-back attempt's diffs with the succeeding attempt's.
    /// </summary>
    public void BeginAttempt() {
        if (!_frames.TryPeek(out var frame))
            return;

        frame.Changes.Clear();
        frame.Details.Clear();
        frame.RecordPending = false;
        frame.ResourceType = null;
        frame.ResourceId = null;
        frame.ParentResourceType = null;
        frame.ParentResourceId = null;
    }

    /// <summary>
    /// Marks the current invocation's success record as enlisted in the ambient transaction: written, but
    /// durable only once that transaction commits. The sink's durability callback promotes it via
    /// <see cref="MarkRecorded"/>; if the commit fails the mark is simply never promoted, so the outer
    /// decorator still records the commit-phase failure on the detached path.
    /// </summary>
    public void MarkRecordPending() {
        if (_frames.TryPeek(out var frame))
            frame.RecordPending = true;
    }

    /// <summary>Marks the current invocation's record as durably written, so the outer decorator does not record again.</summary>
    public void MarkRecorded() {
        if (!_frames.TryPeek(out var frame))
            return;

        frame.RecordPending = false;
        frame.Recorded = true;
    }

    /// <summary>
    /// Sets a detail of the call this scope serves, kept on every record the scope builds, whatever frame and attempt
    /// (ADR-0207). A transport that knows who or what made the call sets it once, before the handler runs: an agent's
    /// tool call records its session and tool-call ids this way. A detail the handler adds under the same name wins.
    /// </summary>
    /// <param name="name">The detail's name, for example <c>agent.session_id</c>.</param>
    /// <param name="value">Its value.</param>
    public void SetCallDetail(string name, string value) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(value);
        (_callDetails ??= new Dictionary<string, string>(StringComparer.Ordinal))[name] = value;
    }

    /// <summary>Drains the current frame into a record. The frame stays open (End closes it).</summary>
    public AuditRecord BuildRecord(AuditOutcome outcome, string? errorKind) {
        if (!_frames.TryPeek(out var frame))
            throw new InvalidOperationException("No audit frame is active.");

        return new AuditRecord {
            Id = Guid.CreateVersion7(),
            OccurredAt = _timeProvider.GetUtcNow(),
            Action = frame.Action,
            Module = frame.Module,
            UserId = frame.UserId,
            // The system scope still answers the tenant it was entered from, and is work of no tenant.
            TenantId = tenant is { IsSystemScope: false } ? tenant.TenantId : null,
            ResourceType = frame.ResourceType ?? frame.DefaultResourceType,
            ResourceId = frame.ResourceId,
            ParentResourceType = frame.ParentResourceType,
            ParentResourceId = frame.ParentResourceId,
            Outcome = outcome,
            ErrorKind = errorKind,
            CorrelationId = Activity.Current?.TraceId.ToString(),
            Changes = frame.Changes.Count > 0 ? frame.Changes.ToArray() : [],
            Details = BuildDetails(frame)
        };
    }

    /// <inheritdoc />
    public void SetResource(string type, string id, string? parentType = null, string? parentId = null) {
        if (!_frames.TryPeek(out var frame))
            return;

        frame.ResourceType = type;
        frame.ResourceId = id;
        frame.ParentResourceType = parentType;
        frame.ParentResourceId = parentId;
    }

    /// <inheritdoc />
    public void SetResourceId(string id) {
        if (!_frames.TryPeek(out var frame))
            return;

        frame.ResourceType ??= frame.DefaultResourceType;
        frame.ResourceId = id;
    }

    /// <inheritdoc />
    public void AddChange(AuditChange change) {
        if (_frames.TryPeek(out var frame))
            frame.Changes.Add(change);
    }

    /// <inheritdoc />
    public void AddDetail(string name, string value) {
        if (_frames.TryPeek(out var frame))
            frame.Details[name] = value;
    }

    private IReadOnlyDictionary<string, string> BuildDetails(Frame frame) {
        if (_callDetails is null)
            return frame.Details.Count > 0 ? new Dictionary<string, string>(frame.Details) : EmptyDetails;

        var details = new Dictionary<string, string>(_callDetails, StringComparer.Ordinal);
        foreach (var (name, value) in frame.Details)
            details[name] = value;
        return details;
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyDetails =
        new Dictionary<string, string>(0);

    private sealed class Frame {
        public required string Action { get; init; }
        public string? Module { get; init; }
        public string? UserId { get; init; }
        public string? DefaultResourceType { get; init; }
        public string? ResourceType { get; set; }
        public string? ResourceId { get; set; }
        public string? ParentResourceType { get; set; }
        public string? ParentResourceId { get; set; }
        public bool Recorded { get; set; }
        public bool RecordPending { get; set; }
        public List<AuditChange> Changes { get; } = [];
        public Dictionary<string, string> Details { get; } = new(StringComparer.Ordinal);
    }
}
