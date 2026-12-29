using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Queues;
using Elarion.AmbientTenant;
using Elarion.Paging;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Webhooks.Operations;

/// <summary>What the module's operations read, limited to the caller's tenant when it is in one (FR-035).</summary>
[UsesCapability(ElarionCapability.Webhooks)]
internal sealed class WebhookBrowser(ISqlSession session, WebhookEndpoints endpoints, IQueueStore queue, IQueueControl control, IServiceProvider services) {
    private static readonly SqlSortMap<WebhookEndpointRow> NewestEndpoints = SqlSortMap<WebhookEndpointRow>
        .CreateBuilder("newest", WebhookEndpointRow.SortBy.Id, SortDirection.Descending)
        .Build();

    private static readonly SqlSortMap<WebhookDeliveryListRow> NewestDeliveries = SqlSortMap<WebhookDeliveryListRow>
        .CreateBuilder("newest", WebhookDeliveryListRow.SortBy.Id, SortDirection.Descending)
        .Build();

    /// <summary>
    /// Why the caller reaches no endpoint and no delivery (FR-035): under a store per tenant the application's own store has none, so a
    /// call in no tenant has nothing to read, and elsewhere a caller in no tenant needs the permission for the webhooks of all.
    /// </summary>
    public AppError? TenantMissing() {
        return TenantLabel.Read(services) is null && services.GetService<IStoreLoop>() is not null
            ? AppError.Forbidden("The webhooks are in the stores of the tenants. Call this in a tenant.", WebhookErrorCodes.TenantRequired)
            : NoTenantCaller.Refuse(services, WebhooksModule.AllTenants, "see or change the webhooks of all tenants", WebhookErrorCodes.TenantRequired);
    }

    /// <summary>The endpoint, for a caller that may see it.</summary>
    public async ValueTask<Result<WebhookEndpointRow>> FindEndpointAsync(Guid id, CancellationToken ct) {
        if (TenantMissing() is { } missing) return missing;
        return await endpoints.FindAsync(id, ct).ConfigureAwait(false) is { } found ? found : NoSuchEndpoint(id);
    }

    public static AppError NoSuchEndpoint(Guid id) {
        return AppError.NotFound($"No webhook endpoint has the id {id}.", WebhookErrorCodes.EndpointNotFound);
    }

    public async Task<WebhookEndpointPage> ListEndpointsAsync(ListWebhookEndpoints query, CancellationToken ct) {
        var page = await session.QueryKeysetPageAsync($"{WebhookEndpointRow.Select} WHERE 1 = 1{TenantLabel.Matches(TenantLabel.Read(services))}", query,
            NewestEndpoints, null, WebhooksModule.MaxPageSize, ct).ConfigureAwait(false);
        return new WebhookEndpointPage {
            Items = await DescribeAsync(page.Items, ct).ConfigureAwait(false), StartCursor = page.StartCursor, EndCursor = page.EndCursor,
            HasNext = page.HasNext, HasPrevious = page.HasPrevious
        };
    }

    public async Task<WebhookEndpointSummary> DescribeAsync(WebhookEndpointRow row, CancellationToken ct) {
        return (await DescribeAsync([row], ct).ConfigureAwait(false))[0];
    }

    public async Task<WebhookDeliveryPage> ListDeliveriesAsync(ListWebhookDeliveries query, CancellationToken ct) {
        var page = await session.QueryKeysetPageAsync(Deliveries(Matching(query.Filter)), query, NewestDeliveries, null, WebhooksModule.MaxPageSize, ct)
            .ConfigureAwait(false);
        return new WebhookDeliveryPage {
            Items = await DescribeAsync(page.Items, ct).ConfigureAwait(false), StartCursor = page.StartCursor, EndCursor = page.EndCursor,
            HasNext = page.HasNext, HasPrevious = page.HasPrevious
        };
    }

    public async Task<WebhookDeliverySummary?> FindDeliveryAsync(Guid id, CancellationToken ct) {
        var row = await session.QueryFirstOrDefaultAsync<WebhookDeliveryListRow>(
            Deliveries(new SqlStatement($"id = {id}{TenantLabel.Matches(TenantLabel.Read(services))}")), ct).ConfigureAwait(false);
        return row is null ? null : (await DescribeAsync([row], ct).ConfigureAwait(false))[0];
    }

    public Task<string?> ReadBodyAsync(Guid eventId, CancellationToken ct) {
        return session.QueryValueOrDefaultAsync<string?>($"SELECT body FROM {WebhookEventRow.Table} WHERE id = {eventId}", ct);
    }

    // The columns of both tables under one name each, so that a page and a filter need not know which is whose.
    private static SqlStatement Deliveries(SqlStatement where) {
        return new SqlStatement(
            $"""
             SELECT id, event_id, endpoint_id, event_type, state, attempts, replays, created_at, last_attempt_at, last_status, last_problem,
                    last_duration_ms, delivered_at, ended_at, trace_id
             FROM (
                 SELECT d.id, d.event_id, d.endpoint_id, d.tenant_id, e.type AS event_type, d.state, d.attempts, d.replays, d.created_at,
                        d.last_attempt_at, d.last_status, d.last_problem, d.last_duration_ms, d.delivered_at, d.ended_at, e.trace_id
                 FROM {WebhookDeliveryRow.Table} d
                 JOIN {WebhookEventRow.Table} e ON e.id = d.event_id) AS deliveries
             WHERE {where}
             """);
    }

    private SqlStatement Matching(WebhookDeliveryFilter? filter) {
        var where = new SqlStatement($"1 = 1{TenantLabel.Matches(TenantLabel.Read(services))}");
        if (filter?.EndpointId is { } endpoint) where += new SqlStatement($" AND endpoint_id = {endpoint}");
        if (filter?.State is { } state) where += new SqlStatement($" AND state = {state}");
        if (filter?.EventType is { Length: > 0 } type) where += new SqlStatement($" AND event_type = {type}");
        if (filter?.CreatedFrom is { } from) where += new SqlStatement($" AND created_at >= {from.ToUniversalTime()}");
        if (filter?.CreatedBefore is { } before) where += new SqlStatement($" AND created_at < {before.ToUniversalTime()}");
        return where;
    }

    private async Task<IReadOnlyList<WebhookEndpointSummary>> DescribeAsync(IReadOnlyList<WebhookEndpointRow> rows, CancellationToken ct) {
        var held = await HeldAsync(rows.Select(static row => row.Id), ct).ConfigureAwait(false);
        return [
            .. rows.Select(row => new WebhookEndpointSummary {
                Id = row.Id, Url = row.Url, Description = row.Description, EventTypes = row.EventTypes, State = row.State, DisabledReason = row.StateReason,
                StateAt = row.StateAt, FailingSince = row.FailingSince, LastSuccessAt = row.LastSuccessAt, CreatedAt = row.CreatedAt,
                RestsUntil = held.GetValueOrDefault(row.Id)?.Until, RestReason = held.GetValueOrDefault(row.Id)?.Reason,
                PreviousSecretUntil = row.PreviousSecret is null ? null : row.PreviousUntil
            })
        ];
    }

    // The queue knows when a delivery is tried next, and whether its endpoint rests.
    private async Task<IReadOnlyList<WebhookDeliverySummary>> DescribeAsync(IReadOnlyList<WebhookDeliveryListRow> rows, CancellationToken ct) {
        var waiting = rows.Where(static row => row.State == WebhookDeliveryState.Waiting).ToArray();
        var due = waiting.Length == 0 ? []
            : (await queue.FindAsync(waiting.Select(static row => row.Id).ToArray(), ct).ConfigureAwait(false)).ToDictionary(static message => message.Id,
                static message => message.DueAt);
        var held = await HeldAsync(waiting.Select(static row => row.EndpointId), ct).ConfigureAwait(false);
        return [
            .. rows.Select(row => new WebhookDeliverySummary {
                Id = row.Id, EventId = row.EventId, EndpointId = row.EndpointId, EventType = row.EventType, State = row.State, Attempts = row.Attempts,
                Replays = row.Replays, CreatedAt = row.CreatedAt, LastAttemptAt = row.LastAttemptAt, LastStatus = row.LastStatus,
                LastProblem = row.LastProblem, LastDurationMs = row.LastDurationMs, DeliveredAt = row.DeliveredAt, EndedAt = row.EndedAt,
                TraceId = row.TraceId,
                NextAttemptAt = due.TryGetValue(row.Id, out var at)
                    ? held.GetValueOrDefault(row.EndpointId) is { } hold && hold.Until > at ? hold.Until : at
                    : null
            })
        ];
    }

    private async Task<Dictionary<Guid, HeldKey>> HeldAsync(IEnumerable<Guid> endpointIds, CancellationToken ct) {
        var keys = endpointIds.Distinct().Select(static id => (MessageKey)id).ToArray();
        return keys.Length == 0
            ? []
            : (await control.FindHeldKeysAsync(WebhookDeliverLayer.Name, keys, ct).ConfigureAwait(false)).ToDictionary(static key => Guid.Parse(key.Key.Text));
    }
}

/// <summary>A delivery with what its event says of it.</summary>
[SqlRecord]
internal sealed partial record WebhookDeliveryListRow {
    public required Guid Id { get; init; }

    public required Guid EventId { get; init; }

    public required Guid EndpointId { get; init; }

    public required string EventType { get; init; }

    public required WebhookDeliveryState State { get; init; }

    public required int Attempts { get; init; }

    public required int Replays { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? LastAttemptAt { get; init; }

    public int? LastStatus { get; init; }

    public WebhookProblem? LastProblem { get; init; }

    public int? LastDurationMs { get; init; }

    public DateTimeOffset? DeliveredAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public string? TraceId { get; init; }
}
