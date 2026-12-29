using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Paging;
using Elarion.AmbientTenant;
using Elarion.Auditing.PostgreSql.Operations;
using Elarion.Paging;
using Elarion.Sql;

namespace Elarion.Auditing.PostgreSql;

/// <summary>A record as a list reads it: never a changed value or a detail, only how many changes there are.</summary>
[SqlRecord("elarion_audit_log")]
internal sealed partial record AuditListRow {
    [SqlKey]
    public required Guid Id { get; init; }

    public required DateTimeOffset OccurredAtUtc { get; init; }

    public required string Action { get; init; }

    public string? Module { get; init; }

    public string? UserId { get; init; }

    public string? TenantId { get; init; }

    public string? ResourceType { get; init; }

    public string? ResourceId { get; init; }

    public string? ParentResourceType { get; init; }

    public string? ParentResourceId { get; init; }

    public required string Outcome { get; init; }

    public string? ErrorKind { get; init; }

    public string? CorrelationId { get; init; }

    public required int ChangeCount { get; init; }

    /// <summary>
    /// The columns, for a <c>SELECT</c>. A text that is no JSON any more counts as no change: one changed row must not keep a
    /// person from the rest of the list. <c>json</c>, not <c>jsonb</c>, which refuses the escaped zero character a value can hold.
    /// </summary>
    public static readonly SqlStatement Columns = SqlStatement.Verbatim(
        "id, occurred_at_utc, action, module, user_id, tenant_id, resource_type, resource_id, parent_resource_type, "
        + "parent_resource_id, outcome, error_kind, correlation_id, "
        + "CASE WHEN changes IS JSON ARRAY THEN json_array_length(changes::json) ELSE 0 END AS change_count");
}

/// <summary>
/// The <see cref="IAuditTrailReader"/> of the durable trail (ADR-0318, spec 0164): each read is one statement over the index
/// its filter has, in the store the scope's trail is in (<see cref="AuditStores"/>), limited to the caller's tenant. Every
/// tenant's entries are read in the system scope alone.
/// </summary>
internal sealed class PostgreSqlAuditTrailReader(
    AuditStores stores,
    AuditRetentionOptions retention,
    TimeProvider time,
    IServiceProvider services,
    IAuditSealSigner? signer = null,
    AuditSealOptions? sealing = null) : IAuditTrailReader {
    /// <summary>The largest page.</summary>
    internal const int MaxPageSize = 100;

    /// <summary>How far a list looks back whose filter no index narrows (spec 0164, FR-012).</summary>
    internal static readonly TimeSpan LooksBack = TimeSpan.FromDays(30);

    private static readonly SqlStatement NewestFirst = SqlStatement.Verbatim("ORDER BY occurred_at_utc DESC, id DESC");
    private static readonly SqlStatement OldestFirst = SqlStatement.Verbatim("ORDER BY occurred_at_utc, id");

    /// <inheritdoc />
    public async ValueTask<Result<AuditTrailPage>> ListAsync(AuditTrailFilter filter, IKeysetPageRequest page,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(page);
        if (Contradiction(filter) is { } contradiction) return contradiction;

        var backward = !string.IsNullOrEmpty(page.Before) && string.IsNullOrEmpty(page.After);
        AuditCursor? cursor = null;
        if ((backward ? page.Before : page.After) is { Length: > 0 } text) {
            cursor = AuditCursor.Read(text);
            if (cursor is null)
                return AppError.Validation("The cursor is not one this list answered.", AuditTrailErrors.MalformedCursor);
        }

        // The bound a list gets by itself moves with the clock. The cursor carries that of the first page, so an entry at the
        // far end is not lost between two pages (FR-016).
        DateTimeOffset? bound = IsNarrow(filter) ? null : cursor?.From ?? (filter.Before ?? time.GetUtcNow()) - LooksBack;
        var from = filter.From ?? bound;
        var leavesOut = LeavesReadsOut(filter);
        var store = stores.Current();
        var size = PageSize.Normalize(page.Size, MaxPageSize);

        var where = Matching(filter, from, TenantOf(store));
        if (leavesOut) {
            string[] reads = [AuditTrailModule.List, AuditTrailModule.Get, AuditTrailModule.Export];
            // One that was refused read nothing, and is what somebody who looks for an attempt must see.
            where += new SqlStatement($" AND NOT (action IN {reads} AND outcome <> {nameof(AuditOutcome.Denied)})");
        }

        if (cursor is not null)
            where += backward
                ? new SqlStatement($" AND (occurred_at_utc, id) > ({cursor.OccurredAt}, {cursor.Id})")
                : new SqlStatement($" AND (occurred_at_utc, id) < ({cursor.OccurredAt}, {cursor.Id})");

        var rows = await store.Session.QueryAsync<AuditListRow>(
                ListStatement(filter, store.Tables, where, backward ? OldestFirst : NewestFirst, size + 1), cancellationToken)
            .ConfigureAwait(false);
        var hasMore = rows.Count > size;
        if (hasMore) rows.RemoveRange(size, rows.Count - size);
        if (backward) rows.Reverse();

        var names = await NamesAsync(rows.Select(static row => row.UserId), cancellationToken).ConfigureAwait(false);
        return new AuditTrailPage {
            Items = [.. rows.Select(row => ItemOf(row, names))],
            StartCursor = rows.Count == 0 ? null : AuditCursor.Write(rows[0], filter.From is null ? bound : null),
            EndCursor = rows.Count == 0 ? null : AuditCursor.Write(rows[^1], filter.From is null ? bound : null),
            HasNext = rows.Count > 0 && (backward || hasMore),
            HasPrevious = rows.Count > 0 && (backward ? hasMore : cursor is not null),
            From = from,
            ReadsLeftOut = leavesOut
        };
    }

    /// <inheritdoc />
    public async ValueTask<AuditTrailEntry?> FindAsync(Guid id, CancellationToken cancellationToken = default) {
        var store = stores.Current();
        var row = await store.Session.QueryFirstOrDefaultAsync<AuditLogRow>(
                $"SELECT * FROM {store.Tables.Log} WHERE id = {id}{TenantLabel.Matches(TenantOf(store))}", cancellationToken)
            .ConfigureAwait(false);
        if (row is null) return null;

        var seal = await SealOfAsync(store, id, cancellationToken).ConfigureAwait(false);
        var record = RecordOf(row, out var unreadable);
        var names = await NamesAsync([row.UserId], cancellationToken).ConfigureAwait(false);
        return new AuditTrailEntry {
            Item = new AuditTrailItem {
                Id = row.Id, OccurredAt = row.OccurredAtUtc, Action = row.Action, Module = row.Module, UserId = row.UserId,
                UserName = NameOf(row.UserId, names), TenantId = row.TenantId, Resource = row.ResourceType,
                ResourceId = row.ResourceId, ParentResource = row.ParentResourceType, ParentResourceId = row.ParentResourceId,
                Outcome = record.Outcome, ErrorKind = row.ErrorKind, TraceId = row.CorrelationId,
                ChangeCount = record.Changes.Count
            },
            Changes = record.Changes, Details = record.Details, Unreadable = unreadable, Seal = seal
        };
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AuditRecord> ReadAsync(AuditTrailFilter filter,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(filter);
        if (Contradiction(filter) is { } contradiction) throw new ArgumentException(contradiction.Message, nameof(filter));

        var store = stores.Current();
        var where = Matching(filter, filter.From, TenantOf(store));
        if (filter is { Resource: { } resource, ResourceId: { } id })
            where += new SqlStatement(
                $" AND ((resource_type = {resource} AND resource_id = {id}) OR (parent_resource_type = {resource} AND parent_resource_id = {id}))");

        var rows = store.Session.QueryUnbufferedAsync<AuditLogRow>(
            $"SELECT * FROM {store.Tables.Log} WHERE {where} {OldestFirst}", cancellationToken);
        await foreach (var row in rows.ConfigureAwait(false)) yield return RecordOf(row, out _);
    }

    /// <inheritdoc />
    public async ValueTask<AuditTrailStatus> StatusAsync(CancellationToken cancellationToken = default) {
        var store = stores.Current();
        var status = new AuditTrailStatus { Sealed = sealing is not null, RetainFor = retention.RetainFor };
        if (!store.IsOneTenants && (IsOutsideTenant(services) || TenantLabel.Read(services) is not null)) return status;

        var (session, tables) = store;
        var extent = new AuditTrailExtent {
            OldestAt = await session.QueryValueAsync<DateTimeOffset?>(
                $"SELECT min(occurred_at_utc) FROM {tables.Log}", cancellationToken).ConfigureAwait(false)
        };
        if (sealing is null) return status with { Extent = extent };

        var newest = await session.QueryFirstOrDefaultAsync<AuditSealRow>(
                $"SELECT * FROM {tables.Seals} WHERE kind = {AuditSealRow.SealKind} ORDER BY seal_no DESC LIMIT 1", cancellationToken)
            .ConfigureAwait(false);
        return status with {
            Extent = extent with {
                NewestSeal = newest?.SealNo, NewestSealAt = newest?.SealedAtUtc,
                Waiting = await session.QueryValueAsync<long>(
                    $"SELECT count(*) FROM {tables.Log} WHERE seal_no IS NULL", cancellationToken).ConfigureAwait(false),
                OldestWaitingAt = await session.QueryValueAsync<DateTimeOffset?>(
                    $"SELECT min(occurred_at_utc) FROM {tables.Log} WHERE seal_no IS NULL", cancellationToken).ConfigureAwait(false)
            }
        };
    }

    /// <summary>The statement of a list's first page, for a test of its plan.</summary>
    internal SqlStatement StatementOf(AuditTrailFilter filter, int limit) {
        var store = stores.Current();
        return ListStatement(filter, store.Tables, Matching(filter, filter.From, TenantOf(store)), NewestFirst, limit);
    }

    /// <summary>What a filter contradicts itself in; <see langword="null"/> for one that does not.</summary>
    internal static AppError? Contradiction(AuditTrailFilter filter) {
        if (filter is { ResourceId: not null, Resource: null })
            return AppError.Validation("The id of a record needs the resource it is a record of.", AuditTrailErrors.InvalidFilter);

        return filter is { From: { } from, Before: { } before } && from >= before
            ? AppError.Validation("The time ends before it begins.", AuditTrailErrors.InvalidFilter)
            : null;
    }

    /// <summary>
    /// Whether the host has tenants and the scope is in none, without having declared that it spans them all: the scope of a
    /// schedule's job, and that of a person whose tenant could not be told.
    /// </summary>
    internal static bool IsOutsideTenant(IServiceProvider services) {
        return services.GetService(typeof(ITenantContext)) is ITenantContext { IsSystemScope: false, TenantId: null };
    }

    // The tenant whose entries the caller sees; null for the whole store.
    private string? TenantOf(AuditStore store) {
        if (store.IsOneTenants) return null;

        return IsOutsideTenant(services)
            ? throw new TenantScopeViolationException(
                "The audit trail was read in no tenant, in a host that has tenants. Enter the tenant (ITenantContext.Scope), or declare "
                + "that the work spans every tenant (ITenantContext.SystemScope). A person without a tenant, such as one whose sign-in "
                + "names none or two, is in no tenant too.")
            : TenantLabel.Read(services);
    }

    // An index finds the entries of one record, of a person and of a trace, whatever their age. Any other filter walks the
    // time index, past every entry that does not match.
    private static bool IsNarrow(AuditTrailFilter filter) {
        return filter is { Resource: not null, ResourceId: not null } or { UserId: not null } or { TraceId: not null };
    }

    private static bool LeavesReadsOut(AuditTrailFilter filter) {
        return filter.IncludeReads is not true
               && filter.Resource != AuditTrailModule.Resource
               && filter.Action?.StartsWith(AuditTrailModule.Resource + ".", StringComparison.Ordinal) != true;
    }

    // Every part of the filter but the id of a record, which is two branches (ListStatement).
    private static SqlStatement Matching(AuditTrailFilter filter, DateTimeOffset? from, string? tenant) {
        var where = new SqlStatement($"1 = 1{TenantLabel.Matches(tenant)}");
        if (from is { } start) where += new SqlStatement($" AND occurred_at_utc >= {start.ToUniversalTime()}");
        if (filter.Before is { } end) where += new SqlStatement($" AND occurred_at_utc < {end.ToUniversalTime()}");
        if (filter.UserId is { } user) where += new SqlStatement($" AND user_id = {user}");
        if (filter.TraceId is { } trace) where += new SqlStatement($" AND correlation_id = {trace}");
        if (filter.Outcome is { } outcome) where += new SqlStatement($" AND outcome = {outcome.ToString()}");
        if (filter.Action is { } action)
            where += action.EndsWith('.')
                ? new SqlStatement($" AND starts_with(action, {action})")
                : new SqlStatement($" AND action = {action}");
        if (filter is { Resource: { } resource, ResourceId: null }) where += new SqlStatement($" AND resource_type = {resource}");
        return where;
    }

    // The entries of a record are those that act on it and those that name it as their parent. Each branch seeks and stops in
    // its own index; one condition with OR would sort everything the record ever had. An entry that names itself as its
    // parent is in the first alone.
    private static SqlStatement ListStatement(AuditTrailFilter filter, AuditTables tables, SqlStatement where, SqlStatement order,
        int limit) {
        if (filter is not { Resource: { } resource, ResourceId: { } id })
            return new SqlStatement(
                $"SELECT {AuditListRow.Columns} FROM {tables.Log} WHERE {where} {order} LIMIT {limit}");

        return new SqlStatement(
            $"""
             SELECT * FROM (
                 (SELECT {AuditListRow.Columns} FROM {tables.Log}
                  WHERE resource_type = {resource} AND resource_id = {id} AND {where} {order} LIMIT {limit})
                 UNION ALL
                 (SELECT {AuditListRow.Columns} FROM {tables.Log}
                  WHERE parent_resource_type = {resource} AND parent_resource_id = {id}
                    AND (resource_type, resource_id) IS DISTINCT FROM ({resource}, {id}) AND {where} {order} LIMIT {limit})
             ) AS entries {order} LIMIT {limit}
             """);
    }

    // The one seal of the entry: its signature, and that its records are the ones it sealed. The chain is what the verification
    // of the whole trail checks.
    private async ValueTask<AuditTrailSeal> SealOfAsync(AuditStore store, Guid id, CancellationToken cancellationToken) {
        if (sealing is null || signer is null) return new AuditTrailSeal { State = AuditSealState.NotSealed };

        var (session, tables) = store;
        if (await session.QueryValueOrDefaultAsync<long?>($"SELECT seal_no FROM {tables.Log} WHERE id = {id}", cancellationToken)
                .ConfigureAwait(false) is not { } number)
            return new AuditTrailSeal { State = AuditSealState.Waiting };

        var seal = await session.QueryFirstOrDefaultAsync<AuditSealRow>(
                $"SELECT * FROM {tables.Seals} WHERE seal_no = {number}", cancellationToken)
            .ConfigureAwait(false);
        if (seal is not { Kind: AuditSealRow.SealKind }) return new AuditTrailSeal { State = AuditSealState.Broken, Number = number };

        var broken = new AuditTrailSeal { State = AuditSealState.Broken, Number = number, SealedAt = seal.SealedAtUtc };
        if (await PostgreSqlAuditTrailVerifier.LayoutOfAsync(signer, seal, cancellationToken).ConfigureAwait(false) is not { } layout)
            return broken;

        var (_, finding) = await PostgreSqlAuditTrailVerifier.RecordsOfAsync(session, tables, seal, layout, cancellationToken)
            .ConfigureAwait(false);
        return finding is not null
            ? broken
            : broken with { State = AuditSealState.Holds, TenantNotCovered = layout == AuditSealLayout.V1 };
    }

    private async ValueTask<IReadOnlyDictionary<string, DirectoryPerson>?> NamesAsync(IEnumerable<string?> users,
        CancellationToken cancellationToken) {
        // From the provider and not a constructor: a host without a people directory reads the trail with ids.
        if (services.GetService(typeof(IPeopleDirectory)) is not IPeopleDirectory people) return null;

        string[] ids = [.. users.OfType<string>().Distinct(StringComparer.Ordinal)];
        return ids.Length == 0 ? null : await people.FindPeopleAsync(ids, cancellationToken).ConfigureAwait(false);
    }

    private static string? NameOf(string? user, IReadOnlyDictionary<string, DirectoryPerson>? names) {
        return user is not null && names is not null && names.TryGetValue(user, out var person) ? person.Name : null;
    }

    private static AuditTrailItem ItemOf(AuditListRow row, IReadOnlyDictionary<string, DirectoryPerson>? names) {
        return new AuditTrailItem {
            Id = row.Id, OccurredAt = row.OccurredAtUtc, Action = row.Action, Module = row.Module, UserId = row.UserId,
            UserName = NameOf(row.UserId, names), TenantId = row.TenantId, Resource = row.ResourceType,
            ResourceId = row.ResourceId, ParentResource = row.ParentResourceType, ParentResourceId = row.ParentResourceId,
            Outcome = OutcomeOf(row.Outcome), ErrorKind = row.ErrorKind, TraceId = row.CorrelationId, ChangeCount = row.ChangeCount
        };
    }

    private static AuditOutcome OutcomeOf(string outcome) {
        return Enum.TryParse<AuditOutcome>(outcome, out var known) ? known : AuditOutcome.Failed;
    }

    // What was recorded, from its row. A text that is no longer the JSON the trail wrote is kept as it is, in the details.
    private static AuditRecord RecordOf(AuditLogRow row, out bool unreadable) {
        unreadable = false;
        AuditChange[]? changes = null;
        Dictionary<string, string>? details = null;
        string? badChanges = null, badDetails = null;
        if (row.Changes is not null)
            try {
                changes = JsonSerializer.Deserialize(row.Changes, AuditingJsonContext.Default.AuditChangeArray);
            }
            catch (JsonException) {
                badChanges = row.Changes;
            }

        if (row.Details is not null)
            try {
                details = JsonSerializer.Deserialize(row.Details, AuditingJsonContext.Default.DictionaryStringString);
            }
            catch (JsonException) {
                badDetails = row.Details;
            }

        if (badChanges is not null || badDetails is not null) {
            unreadable = true;
            details ??= new Dictionary<string, string>(StringComparer.Ordinal);
            if (badChanges is not null) details["unreadable.changes"] = badChanges;
            if (badDetails is not null) details["unreadable.details"] = badDetails;
        }

        return new AuditRecord {
            Id = row.Id, OccurredAt = row.OccurredAtUtc, Action = row.Action, Module = row.Module, UserId = row.UserId,
            TenantId = row.TenantId, ResourceType = row.ResourceType, ResourceId = row.ResourceId,
            ParentResourceType = row.ParentResourceType, ParentResourceId = row.ParentResourceId, Outcome = OutcomeOf(row.Outcome),
            ErrorKind = row.ErrorKind, CorrelationId = row.CorrelationId, Changes = changes ?? [],
            Details = details ?? new Dictionary<string, string>(0)
        };
    }
}

/// <summary>
/// Where a page of the list ends: the time and the id of its entry, and from when on the list looks where it chose that itself.
/// </summary>
internal sealed record AuditCursor(DateTimeOffset OccurredAt, Guid Id, DateTimeOffset? From) {
    // Any fixed number: it keeps the cursor of another list from being read as one of this.
    private const uint Tag = 0x41554454;

    public static string Write(AuditListRow row, DateTimeOffset? from) {
        var writer = new CursorWriter(Tag);
        writer.WriteDateTimeOffset(row.OccurredAtUtc);
        writer.WriteGuid(row.Id);
        writer.WriteBoolean(from is not null);
        if (from is { } bound) writer.WriteDateTimeOffset(bound);
        return writer.ToCursor();
    }

    public static AuditCursor? Read(string text) {
        if (!CursorReader.TryCreate(text, Tag, out var reader)
            || !reader.TryReadDateTimeOffset(out var occurredAt)
            || !reader.TryReadGuid(out var id)
            || !reader.TryReadBoolean(out var bounded))
            return null;

        if (!bounded) return new AuditCursor(occurredAt, id, null);

        return reader.TryReadDateTimeOffset(out var from) ? new AuditCursor(occurredAt, id, from) : null;
    }
}
