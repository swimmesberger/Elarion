using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Webhooks;
using Elarion.AmbientTenant;
using Elarion.CommitNotices;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Webhooks;

/// <summary>
/// The events and deliveries on the scope's session, what a call changes of its endpoint, and the one place that switches an endpoint off
/// because its server is gone.
/// </summary>
/// <remarks>Every transaction changes the endpoint first and the deliveries second, so two of them never wait for each other.</remarks>
internal sealed class WebhookRecords(
    ISqlSession session,
    IQueueStore queue,
    TimeProvider time,
    CommitNotice notice,
    IServiceProvider services,
    ILogger<WebhookRecords> logger) {
    /// <summary>How long an endpoint fails without a success before it is switched off.</summary>
    private static readonly TimeSpan FailsFor = TimeSpan.FromDays(5);

    /// <summary>How long an endpoint may be quiet between two failures that belong together.</summary>
    private static readonly TimeSpan QuietFor = TimeSpan.FromDays(2);

    /// <summary>The time as the database keeps it.</summary>
    public DateTimeOffset Now {
        get {
            var now = time.GetUtcNow().ToUniversalTime();
            return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        }
    }

    // ---- Publish ----------------------------------------------------------------------------------

    /// <summary>The endpoints of the tenant that chose the event type, and in no tenant those of none (FR-004).</summary>
    public Task<List<WebhookReceiverRow>> FindReceiversAsync(string eventType, string? tenant, CancellationToken ct) {
        return session.QueryAsync<WebhookReceiverRow>(
            $"""
             SELECT id, state FROM {WebhookEndpointRow.Table}
             WHERE event_types @> {SqlArray.Of(new[] { eventType })} AND coalesce(tenant_id, '') = {tenant ?? ""}
             ORDER BY id
             """, ct);
    }

    /// <summary>Writes the event, a delivery for each endpoint, and a message for each that is on.</summary>
    public async Task AddAsync(WebhookEventRow published, IReadOnlyList<WebhookReceiverRow> receivers, CancellationToken ct) {
        var ids = receivers.Select(static _ => Guid.CreateVersion7()).ToArray();
        var endpoints = receivers.Select(static receiver => receiver.Id).ToArray();
        var states = receivers.Select(static receiver =>
            (receiver.State == WebhookEndpointState.Enabled ? WebhookDeliveryState.Waiting : WebhookDeliveryState.Skipped).ToString()).ToArray();
        await session.InsertAsync(published, ct).ConfigureAwait(false);
        await session.ExecuteAsync(
                $"""
                 INSERT INTO {WebhookDeliveryRow.Table} (id, event_id, endpoint_id, tenant_id, state, attempts, replays, created_at, ended_at)
                 SELECT d.id, {published.Id}, d.endpoint_id, {published.TenantId}, d.state, 0, 0, {published.CreatedAt},
                        CASE WHEN d.state = 'Skipped' THEN {published.CreatedAt} END
                 FROM unnest({SqlArray.Of(ids)}, {SqlArray.Of(endpoints)}, {SqlArray.Of(states)}) AS d (id, endpoint_id, state)
                 """, ct)
            .ConfigureAwait(false);

        var messages = new List<StoredMessage>(receivers.Count);
        for (var index = 0; index < receivers.Count; index++)
            if (receivers[index].State == WebhookEndpointState.Enabled)
                messages.Add(WebhookDeliverLayer.MessageOf(ids[index], endpoints[index], published.CreatedAt));
        if (messages.Count > 0) await queue.EnqueueManyAsync(messages, ct).ConfigureAwait(false);
        for (var index = messages.Count; index < receivers.Count; index++) CountEnd(WebhookDeliveryState.Skipped);
    }

    // ---- A call -----------------------------------------------------------------------------------

    /// <summary>What a run needs, or <see langword="null"/> when the delivery or its endpoint is gone.</summary>
    public Task<WebhookDueRow?> FindDueAsync(Guid deliveryId, CancellationToken ct) {
        return session.QueryFirstOrDefaultAsync<WebhookDueRow>(
            $"""
             SELECT p.id AS endpoint_id, d.state, e.id AS event_id, e.type AS event_type, e.body, e.created_at AS published_at, p.url, p.secret,
                    p.previous_secret, p.previous_until, p.failures, p.state = 'Enabled' AND e.type = ANY(p.event_types) AS is_wanted
             FROM {WebhookDeliveryRow.Table} d
             JOIN {WebhookEventRow.Table} e ON e.id = d.event_id
             JOIN {WebhookEndpointRow.Table} p ON p.id = d.endpoint_id
             WHERE d.id = {deliveryId}
             """, ct);
    }

    /// <summary>The server took it: whatever it did before is forgotten.</summary>
    public async Task SucceededAsync(WebhookCall call, int attempts, CancellationToken ct) {
        await session.ExecuteAsync(
                $"""
                 UPDATE {WebhookEndpointRow.Table} SET failing_since = NULL, last_failure_at = NULL, failures = 0, last_success_at = {call.At}
                 WHERE id = {call.EndpointId}
                 """, ct)
            .ConfigureAwait(false);
        await WriteAsync(call, attempts, WebhookDeliveryState.Delivered, ct).ConfigureAwait(false);
        await RestAsync(call, ct).ConfigureAwait(false);
    }

    /// <summary>The server did not take it. The endpoint rests or comes to its end, and the delivery waits again unless it <paramref name="ended"/>.</summary>
    public async Task FailedAsync(WebhookCall call, int attempts, bool ended, CancellationToken ct) {
        var now = Now;
        var endpoint = await session.QueryFirstOrDefaultAsync<WebhookFailingRow>(
                $"""
                 UPDATE {WebhookEndpointRow.Table}
                 SET failing_since = CASE WHEN failing_since IS NULL OR last_failure_at < {now - QuietFor} THEN {now} ELSE failing_since END,
                     last_failure_at = {now}, failures = failures + {(call.IsAway ? 1 : 0)}
                 WHERE id = {call.EndpointId} AND state = 'Enabled'
                 RETURNING failing_since, url
                 """, ct)
            .ConfigureAwait(false);
        // Switched off or deleted meanwhile: nothing rests, and nobody is told a second time.
        var end = endpoint is null ? (WebhookDisabledReason?)null
            : call.IsGone ? WebhookDisabledReason.Gone
            : endpoint.FailingSince <= now - FailsFor ? WebhookDisabledReason.Failing : null;
        if (end is { } reason) await SwitchOffAsync(call.EndpointId, endpoint!.Url, reason, now, ct).ConfigureAwait(false);

        await WriteAsync(call, attempts, ended ? WebhookDeliveryState.Failed : null, ct).ConfigureAwait(false);
        if (endpoint is not null && end is null) await RestAsync(call, ct).ConfigureAwait(false);
    }

    /// <summary>Ends a delivery without a call. One that arrived once and was sent again stays delivered (FR-023).</summary>
    public async Task EndAsync(Guid deliveryId, WebhookDeliveryState state, int? attempts, CancellationToken ct) {
        var changed = await session.ExecuteAsync(
                $"""
                 UPDATE {WebhookDeliveryRow.Table}
                 SET state = CASE WHEN delivered_at IS NOT NULL THEN 'Delivered' ELSE {state.ToString()} END, ended_at = {Now},
                     attempts = coalesce({attempts}, attempts)
                 WHERE id = {deliveryId} AND state = 'Waiting'
                 """, ct)
            .ConfigureAwait(false);
        if (changed > 0) CountEnd(state);
    }

    /// <summary>Removes a delivery whose endpoint was deleted while it was published (FR-024).</summary>
    public Task DropAsync(Guid deliveryId, CancellationToken ct) {
        return session.ExecuteAsync($"DELETE FROM {WebhookDeliveryRow.Table} WHERE id = {deliveryId}", ct);
    }

    // ---- Replay -----------------------------------------------------------------------------------

    /// <summary>Sends one delivery again, whether it arrived or not; false when it waits already.</summary>
    public async Task<bool> ReplayAsync(WebhookEndpointRow endpoint, Guid deliveryId, CancellationToken ct) {
        return await ReplayAsync(endpoint, new SqlStatement($"d.id = {deliveryId}"), 1, ct).ConfigureAwait(false) > 0;
    }

    /// <summary>Sends the oldest that never arrived since a time, and answers how many are left.</summary>
    public async Task<(int Count, long Remaining)> ReplayMissedAsync(WebhookEndpointRow endpoint, DateTimeOffset since, int limit, CancellationToken ct) {
        var missed = new SqlStatement($"d.created_at >= {since} AND d.state IN ('Failed', 'Skipped') AND d.delivered_at IS NULL");
        var count = await ReplayAsync(endpoint, missed, limit, ct).ConfigureAwait(false);
        var remaining = count < limit
            ? 0
            : await session.QueryValueAsync<long>($"SELECT count(*) FROM {OfEndpoint(endpoint)} AND {missed}", ct).ConfigureAwait(false);
        return (count, remaining);
    }

    // The message has the id of the delivery again: the one before ended in the transaction that ended the delivery. Somebody who replays the
    // same at the same moment waits for the rows and finds them waiting (FR-023).
    private async Task<int> ReplayAsync(WebhookEndpointRow endpoint, SqlStatement which, int limit, CancellationToken ct) {
        // An operator in no tenant sends the events of a tenant in that one.
        await TenantLabel.SaveCallersRowsAsync(services, ct).ConfigureAwait(false);
        using var tenant = TenantLabel.Enter(services, endpoint.TenantId);
        await using var own = session.CurrentTransaction is null
            ? await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false)
            : null;
        var ids = await session.QueryValuesAsync<Guid>(
                $"""
                 UPDATE {WebhookDeliveryRow.Table} SET state = 'Waiting', attempts = 0, replays = replays + 1, ended_at = NULL
                 WHERE id IN (SELECT d.id FROM {OfEndpoint(endpoint)} AND d.state <> 'Waiting' AND {which} ORDER BY d.id LIMIT {limit} FOR UPDATE OF d)
                 RETURNING id
                 """, ct)
            .ConfigureAwait(false);
        var now = Now;
        if (ids.Count > 0)
            await queue.EnqueueManyAsync([.. ids.Order().Select(id => WebhookDeliverLayer.MessageOf(id, endpoint.Id, now))], ct).ConfigureAwait(false);
        if (own is not null) await own.CommitAsync(ct).ConfigureAwait(false);
        return ids.Count;
    }

    // Only the types the caller was asked about: the endpoint as it was read.
    private static SqlStatement OfEndpoint(WebhookEndpointRow endpoint) {
        return new SqlStatement(
            $"""
             {WebhookDeliveryRow.Table} d JOIN {WebhookEventRow.Table} e ON e.id = d.event_id
             WHERE d.endpoint_id = {endpoint.Id} AND e.type = ANY({SqlArray.Of(endpoint.EventTypes.ToArray())})
             """);
    }

    // -----------------------------------------------------------------------------------------------

    private async Task WriteAsync(WebhookCall call, int attempts, WebhookDeliveryState? end, CancellationToken ct) {
        var answer = call.Answer!;
        var now = Now;
        var isDelivered = end == WebhookDeliveryState.Delivered;
        var changed = await session.ExecuteAsync(
                $"""
                 UPDATE {WebhookDeliveryRow.Table}
                 SET state = CASE WHEN {end is null} THEN state WHEN {isDelivered} OR delivered_at IS NOT NULL THEN 'Delivered' ELSE 'Failed' END,
                     attempts = {attempts}, last_attempt_at = {call.At}, last_status = {answer.Status}, last_problem = {WebhookProblems.Of(answer)},
                     last_duration_ms = {(int?)answer.TookForUser?.TotalMilliseconds},
                     delivered_at = CASE WHEN {isDelivered} THEN coalesce(delivered_at, {now}) ELSE delivered_at END,
                     ended_at = {(end is null ? (DateTimeOffset?)null : now)}
                 WHERE id = {call.DeliveryId} AND state = 'Waiting'
                 """, ct)
            .ConfigureAwait(false);
        if (changed > 0 && end is { } state) CountEnd(state);
    }

    // The transaction that writes the end of a call also keeps the next one back, so no other node calls in between.
    private async Task RestAsync(WebhookCall call, CancellationToken ct) {
        if (call.Rest <= TimeSpan.Zero) return;

        await services.GetRequiredService<IQueueControl>()
            .HoldKeyAsync(WebhookDeliverLayer.Name, call.EndpointId, Now + call.Rest,
                call.IsAway ? "The server of the endpoint is away." : "The server of the endpoint is slow.", ct)
            .ConfigureAwait(false);
    }

    private async Task SwitchOffAsync(Guid endpointId, string url, WebhookDisabledReason reason, DateTimeOffset now, CancellationToken ct) {
        await session.ExecuteAsync(
                $"""
                 UPDATE {WebhookEndpointRow.Table} SET state = 'Disabled', state_reason = {reason}, state_at = {now}, version = version + 1
                 WHERE id = {endpointId}
                 """, ct)
            .ConfigureAwait(false);
        notice.AfterCommit(session, () => {
            WebhookTelemetry.RecordDisabled(reason);
            logger.LogWarning("The webhook endpoint {EndpointId} was switched off: {Reason}.", endpointId,
                reason == WebhookDisabledReason.Gone ? "its server answered 410 Gone" : "it failed for five days without a success");
        });
        // A host whose modules consume the event has a bus: it does not start without one.
        if (services.GetService<IIntegrationEventBus>() is { } bus)
            await bus.PublishAsync(new WebhookEndpointDisabled { EndpointId = endpointId, Url = url, Reason = reason }, ct).ConfigureAwait(false);
    }

    private void CountEnd(WebhookDeliveryState state) {
        notice.AfterCommit(session, () => WebhookTelemetry.RecordEnded(state));
    }
}
