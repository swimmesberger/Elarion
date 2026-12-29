using System.ComponentModel;
using System.Globalization;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Pipeline;

namespace Elarion.Auditing.PostgreSql.Operations;

/// <summary>Lists the entries of the audit trail that match a filter, newest first, a page at a time.</summary>
public sealed record ListAuditTrail : IQuery, IKeysetPageRequest {
    /// <summary>
    /// Which entries; <see langword="null"/> for every entry of the last thirty days that no read of the trail made.
    /// </summary>
    [Description("Which entries; leave it out for the last thirty days.")]
    public AuditTrailFilter? Filter { get; init; }

    /// <inheritdoc />
    [Description("The endCursor of the page before, to read the page after it.")]
    public string? After { get; init; }

    /// <inheritdoc />
    [Description("The startCursor of the page after, to read the page before it.")]
    public string? Before { get; init; }

    /// <summary>How many entries a page holds: 20 unless set, at most <see cref="AuditTrailModule.MaxPageSize"/>.</summary>
    [Description("How many entries a page holds: 20 unless set, at most 100.")]
    public int Size { get; init; } = 20;
}

/// <summary>Reads one entry of the audit trail.</summary>
public sealed record GetAuditEntry : IQuery {
    /// <summary>The entry's id.</summary>
    [Description("The entry's id.")]
    public required Guid Id { get; init; }
}

/// <summary>Reads whether the audit trail is sealed, how long it is kept and how far it reaches.</summary>
public sealed record GetAuditTrailStatus : IQuery;

/// <summary>
/// Exports the entries of a time as a CSV file, with the filter of <c>auditTrail.list</c>. The parts are the parameters of the
/// route: <c>audit-trail/export?from=2026-12-01T00:00:00Z&amp;before=2027-01-01T00:00:00Z&amp;resource=invoices</c>.
/// </summary>
public sealed record ExportAuditTrail : IQuery {
    /// <summary>The entries from this time on; required.</summary>
    [Description("The entries from this time on; required.")]
    public DateTimeOffset? From { get; init; }

    /// <summary>The entries before this time, at most 366 days after <see cref="From"/>; required.</summary>
    [Description("The entries before this time, at most 366 days after from; required.")]
    public DateTimeOffset? Before { get; init; }

    /// <inheritdoc cref="AuditTrailFilter.Resource"/>
    [Description("The entries of one resource type, such as invoices.")]
    public string? Resource { get; init; }

    /// <inheritdoc cref="AuditTrailFilter.ResourceId"/>
    [Description("The id of one record of the resource; needs resource.")]
    public string? ResourceId { get; init; }

    /// <inheritdoc cref="AuditTrailFilter.UserId"/>
    [Description("The entries of one person, by their id.")]
    public string? UserId { get; init; }

    /// <inheritdoc cref="AuditTrailFilter.Action"/>
    [Description("The entries of one operation, or with a trailing dot of every operation that begins with it.")]
    public string? Action { get; init; }

    /// <inheritdoc cref="AuditTrailFilter.Outcome"/>
    [Description("The entries with one outcome: Succeeded, Failed or Denied.")]
    public AuditOutcome? Outcome { get; init; }

    /// <inheritdoc cref="AuditTrailFilter.TraceId"/>
    [Description("The entries of one trace, by its id.")]
    public string? TraceId { get; init; }
}

/// <summary>
/// Lists the entries of the audit trail that match a filter, newest first: who did what to which record, when and with what
/// outcome, never a changed value or a detail. The call leaves an entry that names the filter.
/// </summary>
[Operation(AuditTrailModule.List, Transports = AuditTrailModule.Transports)]
[Auditable(Resource = AuditTrailModule.Resource)]
[Description("Lists the entries of the audit trail that match a filter (record, person, time, operation, outcome, trace), newest first, a page at a time: who did what, when and with what outcome, without the changed values. The call is recorded.")]
[ProducesError(AuditTrailErrors.InvalidFilter, ErrorKind.Validation)]
[ProducesError(AuditTrailErrors.MalformedCursor, ErrorKind.Validation)]
[ProducesError(AuditTrailErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class ListAuditTrailHandler(IAuditTrailReader trail, IAuditScope audit, IServiceProvider services)
    : IHandler<ListAuditTrail, Result<AuditTrailPage>> {
    /// <inheritdoc />
    public async ValueTask<Result<AuditTrailPage>> HandleAsync(ListAuditTrail query, CancellationToken ct) {
        var filter = query.Filter ?? new AuditTrailFilter();
        // Before the read, so that a list that was refused or failed says what it asked for.
        AuditTrailModule.Describe(audit, filter, filter.From);
        if (AuditTrailModule.OutsideTenant(services) is { } outside) return outside;

        using var all = AuditTrailModule.EnterAllTenants(services);
        var page = await trail.ListAsync(filter, query, ct).ConfigureAwait(false);
        if (page.IsSuccess) AuditTrailModule.Describe(audit, filter, page.Value.From);
        return page;
    }
}

/// <summary>
/// Reads one entry with the values that were changed, its details and trace, and whether its seal holds. The call leaves an
/// entry that names the one it read, also when there is none the caller may see.
/// </summary>
[Operation(AuditTrailModule.Get, Transports = AuditTrailModule.Transports)]
[Auditable(Resource = AuditTrailModule.Resource)]
[Description("Reads one entry of the audit trail by its id, with the changed values before and after, its details, its trace id and whether its seal holds. The call is recorded.")]
[ProducesError(AuditTrailErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(AuditTrailErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class GetAuditEntryHandler(IAuditTrailReader trail, IAuditScope audit, IServiceProvider services)
    : IHandler<GetAuditEntry, Result<AuditTrailEntry>> {
    /// <inheritdoc />
    public async ValueTask<Result<AuditTrailEntry>> HandleAsync(GetAuditEntry query, CancellationToken ct) {
        audit.SetResourceId(query.Id.ToString());
        if (AuditTrailModule.OutsideTenant(services) is { } outside) return outside;

        using var all = AuditTrailModule.EnterAllTenants(services);
        return await trail.FindAsync(query.Id, ct).ConfigureAwait(false) is { } entry
            ? entry
            : AppError.NotFound($"The audit trail has no entry {query.Id}.", AuditTrailErrors.NotFound);
    }
}

/// <summary>
/// Reads whether the trail is sealed, how long entries are kept and, for a caller who sees the whole trail, since when it
/// reaches back, its newest seal and the entries that wait for one.
/// </summary>
[Operation(AuditTrailModule.Status, Transports = AuditTrailModule.Transports)]
[Description("Reads whether the audit trail is sealed, how long entries are kept and, for a caller who sees the whole trail, its oldest entry, its newest seal and how many entries wait for one.")]
internal sealed class GetAuditTrailStatusHandler(IAuditTrailReader trail, IServiceProvider services)
    : IHandler<GetAuditTrailStatus, Result<AuditTrailStatus>> {
    /// <inheritdoc />
    public async ValueTask<Result<AuditTrailStatus>> HandleAsync(GetAuditTrailStatus query, CancellationToken ct) {
        // A caller in no tenant who may not read every tenant's entries gets what a caller in a tenant does.
        using var all = AuditTrailModule.EnterAllTenants(services);
        return await trail.StatusAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Answers the entries of a time as one CSV file, oldest first, with the changes and details of each: every entry that matches,
/// the reads of the trail among them. The file is written while it is read, and the call leaves its entry before the first byte.
/// </summary>
[Operation(AuditTrailModule.Export)]
[HttpEndpoint("audit-trail/export")]
[Auditable(Resource = AuditTrailModule.Resource)]
[Description("Exports the entries of the audit trail in a time of at most 366 days as a CSV file, with the changes and details of each. The call is recorded.")]
[ProducesError(AuditTrailErrors.InvalidFilter, ErrorKind.Validation)]
[ProducesError(AuditTrailErrors.InvalidRange, ErrorKind.Validation)]
[ProducesError(AuditTrailErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class ExportAuditTrailHandler(IAuditTrailReader trail, IAuditScope audit, IServiceProvider services)
    : IHandler<ExportAuditTrail, Result<ElarionStreamedFile>> {
    /// <inheritdoc />
    public ValueTask<Result<ElarionStreamedFile>> HandleAsync(ExportAuditTrail query, CancellationToken ct) {
        var filter = new AuditTrailFilter {
            Resource = query.Resource, ResourceId = query.ResourceId, UserId = query.UserId, From = query.From, Before = query.Before,
            Action = query.Action, Outcome = query.Outcome, TraceId = query.TraceId
        };
        AuditTrailModule.Describe(audit, filter, filter.From);
        if (AuditTrailModule.OutsideTenant(services) is { } outside) return ValueTask.FromResult<Result<ElarionStreamedFile>>(outside);

        if (query.From is not { } from || query.Before is not { } before)
            return Refuse("An export needs a time range: name from and before.", AuditTrailErrors.InvalidRange);
        if (from >= before) return Refuse("The time ends before it begins.", AuditTrailErrors.InvalidRange);
        if (before - from > TimeSpan.FromDays(AuditTrailModule.MaxExportDays))
            return Refuse($"An export covers at most {AuditTrailModule.MaxExportDays} days; take a longer time in parts.",
                AuditTrailErrors.InvalidRange);
        if (query is { ResourceId: not null, Resource: null })
            return Refuse("The id of a record needs the resource it is a record of.", AuditTrailErrors.InvalidFilter);

        var name = string.Create(CultureInfo.InvariantCulture,
            $"audit-trail-{from.UtcDateTime:yyyy-MM-dd}-{before.UtcDateTime:yyyy-MM-dd}.csv");
        return ValueTask.FromResult<Result<ElarionStreamedFile>>(ElarionStreamedFile.FromWriter(
            async (body, token) => {
                // Entered where the entries are read, which is after the handler has answered.
                using var all = AuditTrailModule.EnterAllTenants(services);
                await AuditTrailCsv.WriteAsync(body, trail.ReadAsync(filter, token), token).ConfigureAwait(false);
            },
            AuditTrailCsv.ContentType) with { FileName = name, CacheControl = "no-store" });
    }

    private static ValueTask<Result<ElarionStreamedFile>> Refuse(string message, string code) {
        return ValueTask.FromResult<Result<ElarionStreamedFile>>(AppError.Validation(message, code));
    }
}
