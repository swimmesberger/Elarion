using System.Diagnostics;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.StoreLoop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Messaging.Outbox;

/// <summary>
/// Polls the outbox, claims eligible target-group envelopes, dispatches them on isolated scopes, and
/// finalizes each — the durable, after-commit delivery tier.
/// </summary>
/// <remarks>
/// <para>
/// Delivery is at-least-once: a message redelivers if the worker crashes after dispatch but before finalizing, or if
/// a consumer throws (only that target group retries until <see cref="OutboxOptions.MaxDeliveryAttempts"/>). Consumers
/// must still be idempotent across crash windows. A claim lease lets a crashed worker's deliveries be reclaimed,
/// and the conditional claim makes running multiple instances safe.
/// </para>
/// <para>
/// Under a store per tenant every tenant store has an outbox of its own (ADR-0160). A cycle then visits every tenant
/// store the node serves through the loop across stores (<see cref="IStoreLoop"/>, ADR-0164), a few at a time, drains
/// each, and delivers each message in a scope inside its tenant, so that a consumer writes to the store the event was
/// published in. A tenant whose cycle fails is logged and the others are delivered. On a host with one database there is
/// no loop, and a cycle runs once, as it always did.
/// </para>
/// </remarks>
internal sealed class OutboxDeliveryService : BackgroundService {
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly OutboxEventDispatcher _dispatcher;
    private readonly OutboxOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OutboxDeliveryService> _logger;
    private readonly IStoreLoop? _stores;

    // Made once: a cycle runs every poll.
    private readonly Func<IServiceScopeFactory, CancellationToken, Task> _drain;
    private readonly Func<IServiceScopeFactory, CancellationToken, Task> _purge;

    public OutboxDeliveryService(
        IServiceScopeFactory scopeFactory,
        OutboxEventDispatcher dispatcher,
        OutboxOptions options,
        TimeProvider timeProvider,
        ILogger<OutboxDeliveryService> logger,
        IStoreLoop? stores = null) {
        _scopeFactory = scopeFactory;
        _dispatcher = dispatcher;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
        _stores = stores;
        _drain = DrainAsync;
        _purge = PurgeAsync;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        using var timer = new PeriodicTimer(_options.PollingInterval, _timeProvider);

        // Retention purging is a maintenance sweep, not per-poll work: without a cadence guard every idle poll
        // (default 1 s) would issue the purge DELETE on every node. Track the last purge and re-run only once
        // per PurgeInterval; a failed purge waits for the next interval rather than hammering every tick.
        var lastPurge = _timeProvider.GetUtcNow();

        while (!stoppingToken.IsCancellationRequested) {
            try {
                await EveryStore.RunAsync(_stores, _scopeFactory, _drain, _logger, "Outbox delivery cycle", stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                break;
            }
            catch (Exception ex) {
                // A failed cycle (e.g. a transient database error) must not stop the worker; the next tick retries.
                _logger.LogError(ex, "Outbox delivery cycle failed.");
            }

            var now = _timeProvider.GetUtcNow();
            if (now - lastPurge >= _options.PurgeInterval) {
                lastPurge = now;
                try {
                    if (_options.RetentionPeriod is not null)
                        await EveryStore.RunAsync(_stores, _scopeFactory, _purge, _logger, "Outbox retention purge",
                            stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                    break;
                }
                catch (Exception ex) {
                    _logger.LogError(ex, "Outbox retention purge failed.");
                }
            }

            if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false)) break;
        }
    }

    /// <summary>
    /// Delivers one store's outbox: a full batch likely means more work is waiting, so it claims again without waiting
    /// until a batch comes back short.
    /// </summary>
    private async Task DrainAsync(IServiceScopeFactory scopes, CancellationToken ct) {
        while (await ProcessBatchAsync(scopes, ct).ConfigureAwait(false) >= _options.BatchSize)
            ct.ThrowIfCancellationRequested();
    }

    private async Task<int> ProcessBatchAsync(IServiceScopeFactory scopes, CancellationToken ct) {
        await using var pollScope = scopes.CreateAsyncScope();

        var store = pollScope.ServiceProvider.GetRequiredService<IOutboxStore>();
        var roleLeases = pollScope.ServiceProvider.GetService<IRoleLeaseRegistry>()?.Leases
            .ToDictionary(static lease => lease.Role, StringComparer.Ordinal);
        var heldRoles = roleLeases?.Values
            .Where(static lease => lease.IsHeld)
            .Select(static lease => lease.Role)
            .ToArray() ?? [];

        var lockId = Guid.CreateVersion7();
        var leaseUntil = _timeProvider.GetUtcNow() + _options.LeaseDuration;
        var claimed = await store.ClaimPendingAsync(
            lockId,
            leaseUntil,
            _options.BatchSize,
            heldRoles,
            ct).ConfigureAwait(false);

        foreach (var group in claimed) {
            ct.ThrowIfCancellationRequested();
            if (group.TargetRole is { } targetRole
                && (roleLeases is null
                    || !roleLeases.TryGetValue(targetRole, out var targetLease)
                    || !targetLease.IsHeld)) {
                if (!await store.ReleaseClaimAsync(group.Id, lockId, ct).ConfigureAwait(false))
                    LogLeaseLost(group);
                else
                    _logger.LogInformation(
                        "Released outbox delivery group {GroupId} for role '{Role}' because this process no longer holds the role.",
                        group.Id,
                        targetRole);

                continue;
            }

            await DeliverAsync(scopes, store, lockId, group, ct).ConfigureAwait(false);
        }

        return claimed.Count;
    }

    // The consumer's scope comes from the store's scope factory: under a store per tenant it is inside the tenant whose
    // outbox holds the message.
    private async Task DeliverAsync(IServiceScopeFactory scopes, IOutboxStore store, Guid lockId, OutboxMessage message,
        CancellationToken ct) {
        // Parent the consume span on the traceparent persisted at publish time, so delivery stays in the
        // publishing operation's trace even on another worker instance or after a restart.
        ActivityContext.TryParse(message.TraceParent, null, true, out var traceParent);
        using var activity = EventTelemetry.Source.HasListeners()
            ? EventTelemetry.Source.StartActivity($"consume {message.EventType}", ActivityKind.Internal, traceParent)
            : null;
        if (activity is not null) {
            activity.SetTag("messaging.event.type", message.EventType);
            activity.SetTag("messaging.event.plane", "integration");
            activity.SetTag("messaging.correlation_id", message.CorrelationId);
            activity.SetTag("messaging.message.id", message.MessageId);
            activity.SetTag("messaging.outbox.delivery_group_id", message.Id);
            activity.SetTag("messaging.outbox.target_role", message.TargetRole);
            activity.SetTag("messaging.outbox.attempt", message.Attempts + 1);
        }

        var startTimestamp = Stopwatch.GetTimestamp();
        try {
            OutboxDispatchOutcome outcome;
            await using (var consumerScope = scopes.CreateAsyncScope()) {
                // The consumers run in the tenant the event was published in (ADR-0190).
                using var tenant = message.TenantId is { } tenantId
                    ? consumerScope.ServiceProvider.GetService<ITenantContext>()?.Scope(tenantId)
                    : null;
                outcome = await _dispatcher.DispatchAsync(consumerScope.ServiceProvider, message, ct)
                    .ConfigureAwait(false);
            }

            if (outcome is OutboxDispatchOutcome.Unresolvable) {
                // The event type resolves to no consumer or the payload is null — a retry can never succeed, so park
                // the message for inspection instead of redelivering it every poll (the dispatcher already logged why).
                var parked = await store.MarkPermanentlyFailedAsync(
                    message.Id,
                    lockId,
                    "Event type unresolvable or payload null; parked for inspection.",
                    ct).ConfigureAwait(false);
                if (!parked) LogLeaseLost(message);

                EventTelemetry.RecordDelivery(
                    message.EventType, "unresolvable", Stopwatch.GetElapsedTime(startTimestamp));
                return;
            }

            if (!await store.MarkProcessedAsync(message.Id, lockId, _timeProvider.GetUtcNow(), ct).ConfigureAwait(false))
                LogLeaseLost(message);

            EventTelemetry.RecordDelivery(
                message.EventType, "delivered", Stopwatch.GetElapsedTime(startTimestamp));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // Shutdown mid-delivery: leave the lease to expire so another worker reclaims the message.
            throw;
        }
        catch (Exception ex) {
            activity?.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection {
                { "exception.type", ex.GetType().FullName },
                { "exception.message", ex.Message }
            }));
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            EventTelemetry.RecordDelivery(
                message.EventType, "failed", Stopwatch.GetElapsedTime(startTimestamp));
            _logger.LogError(
                ex,
                "Delivery group {GroupId} of outbox message {MessageId} for role {TargetRole} ({EventType}, correlation {CorrelationId}) failed on attempt {Attempt}.",
                message.Id,
                message.MessageId,
                message.TargetRole,
                message.EventType,
                message.CorrelationId,
                message.Attempts + 1);
            var retryVisibleAfter = _timeProvider.GetUtcNow()
                                    + RetryDelay(
                                        message.Attempts + 1,
                                        _options.BaseRetryDelay,
                                        _options.MaxRetryDelay);
            if (!await store.MarkFailedAsync(message.Id, lockId, Describe(ex), retryVisibleAfter, ct)
                    .ConfigureAwait(false)) LogLeaseLost(message);
        }
    }

    private void LogLeaseLost(OutboxMessage message) {
        // Zero rows updated means our lease expired and another worker legitimately reclaimed the message while we
        // were dispatching. Finalizing anyway would wipe the new owner's active lease and cause overlapping
        // redelivery, so we skip and let the current owner finalize it.
        _logger.LogWarning(
            "Outbox delivery group {GroupId} for message {MessageId} ({EventType}) lease was lost before finalizing; another worker reclaimed it. Skipping finalize.",
            message.Id,
            message.MessageId,
            message.EventType);
    }

    private async Task PurgeAsync(IServiceScopeFactory scopes, CancellationToken ct) {
        if (_options.RetentionPeriod is not { } retention) return;

        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
        var purged = await store.PurgeProcessedAsync(_timeProvider.GetUtcNow() - retention, ct).ConfigureAwait(false);
        if (purged > 0) _logger.LogInformation("Outbox retention purge deleted {Count} processed message(s).", purged);
    }

    /// <summary>
    /// Exponential backoff: <c>baseDelay × 2^(attempt-1)</c>, capped at <paramref name="maxDelay"/>, so a failing group
    /// is not claimed again until it elapses and never blocks the head of the queue.
    /// </summary>
    internal static TimeSpan RetryDelay(int attempt, TimeSpan baseDelay, TimeSpan maxDelay) {
        if (baseDelay <= TimeSpan.Zero) return TimeSpan.Zero;

        // Shift on ticks with a guarded exponent so a large attempt count can never overflow into a negative delay.
        var exponent = Math.Clamp(attempt - 1, 0, 30);
        var scaled = baseDelay.Ticks * (1L << exponent);
        if (scaled <= 0 || scaled > maxDelay.Ticks) return maxDelay;

        return TimeSpan.FromTicks(scaled);
    }

    private static string Describe(Exception ex) {
        var text = $"{ex.GetType().FullName}: {ex.Message}";
        return text.Length <= 2048 ? text : text[..2048];
    }
}
