using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Messaging.InMemory;

/// <summary>
/// Drains flushed integration events and delivers each to its registered consumers on a fresh DI
/// scope, isolated from the originating command.
/// </summary>
/// <remarks>
/// This is the in-memory delivery tier. It is best-effort: events flushed but not yet delivered
/// when the process exits are lost. A consumer failure is logged and isolated so it neither fails
/// the originating command nor blocks other consumers; the in-memory tier does not retry. Use the
/// EF Core transactional outbox for at-least-once guarantees.
/// </remarks>
internal sealed class EventDispatchPump : BackgroundService {
    // Ambient state (ADR-0247): whether a publish comes from the flow that reads this pump's channel, which must not wait
    // for room in it, because it is its only reader. A marker in the delivery's scope was tried: a consumer that publishes
    // from a scope of its own would wait, and its event would be dropped when the wait ends. Set once in ExecuteAsync, on
    // the pump's own flow; set by mistake, it puts an event into the overflow queue and never loses one.
    private static readonly AsyncLocal<EventDispatchPump?> DeliveryFlow = new();

    private readonly EventSubscriptionRegistry _registry;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly EventBusOptions _options;
    private readonly ILogger<EventDispatchPump> _logger;
    private readonly Channel<EventEnvelope> _channel;

    // What a consumer handed over while the channel was full; only the pump reads it.
    private readonly ConcurrentQueue<EventEnvelope> _overflow = new();

    // Cancelled once stopping is requested: a hand-over waits for room only while a reader is there to make it. Never
    // disposed: it has no timer, and a late hand-over may still read its token.
    private readonly CancellationTokenSource _stopped = new();
    private volatile bool _reading;

    public EventDispatchPump(
        EventSubscriptionRegistry registry,
        IServiceScopeFactory scopeFactory,
        EventBusOptions options,
        ILogger<EventDispatchPump> logger) {
        _registry = registry;
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
        _channel = Channel.CreateBounded<EventEnvelope>(
            new BoundedChannelOptions(Math.Max(1, options.DeliveryChannelCapacity)) {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
    }

    /// <summary>
    /// Hands over an envelope published outside any transaction. The caller's token is honoured: the event is accepted
    /// only when this returns, so a cancelled caller sees the failure. See <see cref="HandOverAsync"/> for the wait.
    /// </summary>
    public ValueTask EnqueueAsync(EventEnvelope envelope, CancellationToken ct) {
        return HandOverAsync(envelope, "published outside a transaction", ct);
    }

    /// <summary>
    /// Hands over an envelope whose transaction has <b>committed</b>. The caller's token is deliberately not taken: the
    /// writes are durable, so a client that cancels now (a disconnect right after the commit) must not lose the event.
    /// See <see cref="HandOverAsync"/> for the wait.
    /// </summary>
    public ValueTask EnqueueCommittedAsync(EventEnvelope envelope) {
        return HandOverAsync(envelope, "after its transaction committed", CancellationToken.None);
    }

    /// <summary>
    /// Enqueues an envelope from a <b>synchronous</b> commit interceptor path, where an <c>await</c> is not available.
    /// </summary>
    /// <remarks>
    /// Blocking a synchronous commit thread on a full channel would stall it with no way out, so the policy here is
    /// <b>try, then overflow or drop</b>: a non-blocking <see cref="ChannelWriter{T}.TryWrite"/>; when the channel is
    /// full, the pump's own flow (a consumer) puts the event in the overflow the pump drains, and any other caller drops
    /// it with an Error log naming it. The async paths (<see cref="EnqueueAsync"/>, <see cref="EnqueueCommittedAsync"/>)
    /// wait for room instead, within the bounds <see cref="HandOverAsync"/> sets.
    /// </remarks>
    public void EnqueueSynchronously(EventEnvelope envelope) {
        if (!_options.Enabled || _channel.Writer.TryWrite(envelope)) return;

        if (InDeliveryFlow) {
            _overflow.Enqueue(envelope);
            return;
        }

        LogDropped(envelope, "from a synchronous commit", "the delivery channel was full");
    }

    /// <summary>
    /// Puts an envelope in the channel, waiting for room only where waiting can end.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>The pump's own flow (a consumer, or anything it awaits) never waits: the pump is the channel's only reader
    /// and is waiting for that consumer, so the wait would never end. Such an event goes to an unbounded overflow that
    /// the pump drains after the envelope it is delivering, so nothing a consumer commits is lost. The overflow grows only
    /// with what consumers publish while the channel is full.</item>
    /// <item>Any other caller waits while the pump reads, for at most <see cref="EventBusOptions.DeliveryChannelWaitTimeout"/>:
    /// the pump makes room one consumer at a time, so a longer wait means a consumer is stuck, and a request must not
    /// hang behind it. Once stopping is requested the wait ends at once. An event the pump cannot take in time is
    /// dropped with an Error log naming it.</item>
    /// <item>The caller's token, when it has one (a publish outside a transaction), ends the wait with an
    /// <see cref="OperationCanceledException"/>.</item>
    /// </list>
    /// </remarks>
    private async ValueTask HandOverAsync(EventEnvelope envelope, string when, CancellationToken ct) {
        if (!_options.Enabled || _channel.Writer.TryWrite(envelope)) return;

        if (InDeliveryFlow) {
            _overflow.Enqueue(envelope);
            return;
        }

        if (!_reading) {
            LogDropped(envelope, when, "the delivery channel was full and the delivery pump is not running");
            return;
        }

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopped.Token);
        if (_options.DeliveryChannelWaitTimeout != Timeout.InfiniteTimeSpan)
            wait.CancelAfter(_options.DeliveryChannelWaitTimeout < TimeSpan.Zero
                ? TimeSpan.Zero
                : _options.DeliveryChannelWaitTimeout);
        try {
            await _channel.Writer.WriteAsync(envelope, wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            LogDropped(envelope, when, _stopped.IsCancellationRequested
                ? "the delivery channel was full and the delivery pump is stopping"
                : $"the delivery channel stayed full for {_options.DeliveryChannelWaitTimeout}");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!_options.Enabled) return;

        // Marks this flow, and every consumer it awaits, as the pump's delivery flow: a hand-over from it never waits
        // (an async method's change to an AsyncLocal does not reach its caller, so the host's flow is unaffected).
        DeliveryFlow.Value = this;
        _reading = true;
        // Stopping releases every waiting hand-over at once, even while a consumer still runs.
        await using var stopping = stoppingToken.Register(static state => ((EventDispatchPump)state!).StopReading(), this)
            .ConfigureAwait(false);
        try {
            await foreach (var envelope in _channel.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false)) {
                await ProcessAsync(envelope, stoppingToken).ConfigureAwait(false);
                while (_overflow.TryDequeue(out var overflowed))
                    await ProcessAsync(overflowed, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // Expected on shutdown; drain whatever was already handed over below.
        }
        finally {
            StopReading();
        }

        await DrainAsync().ConfigureAwait(false);
    }

    private bool InDeliveryFlow => ReferenceEquals(DeliveryFlow.Value, this);

    private void StopReading() {
        _reading = false;
        _stopped.Cancel();
    }

    private void LogDropped(EventEnvelope envelope, string when, string reason) {
        _logger.LogError(
            "Dropped integration event '{Event}' {When}: {Reason} (capacity {Capacity}). Increase "
            + "EventBus:DeliveryChannelCapacity, or use the transactional outbox for durable delivery.",
            envelope.EventType,
            when,
            reason,
            _options.DeliveryChannelCapacity);
    }

    private async ValueTask DrainAsync() {
        // Deliberate CancellationToken.None: a graceful shutdown drains events already handed over after a successful
        // commit, and what their consumers put in the overflow. The in-memory tier makes no durability promise on crash.
        while (_channel.Reader.TryRead(out var envelope) || _overflow.TryDequeue(out envelope))
            await ProcessAsync(envelope, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Processes one flushed envelope, guarding the <b>whole</b> operation — scope creation and registry lookup
    /// included — so a failure there (a broken scope factory, a registry that throws) logs and the loop continues,
    /// rather than escaping <c>ExecuteAsync</c> and stopping delivery for the process lifetime. Only a genuine stop
    /// (an <see cref="OperationCanceledException"/> tied to the stopping token) is rethrown to exit the loop.
    /// </summary>
    private async ValueTask ProcessAsync(EventEnvelope envelope, CancellationToken ct) {
        try {
            await DispatchAsync(envelope, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        }
        catch (Exception ex) {
            _logger.LogError(
                ex,
                "Failed to dispatch integration event '{Event}' to its consumers; skipping it and continuing.",
                envelope.EventType);
        }
    }

    private async ValueTask DispatchAsync(EventEnvelope envelope, CancellationToken ct) {
        var subscribers = _registry.GetIntegrationSubscribers(envelope.EventType);
        if (subscribers.Length == 0) return;

        // Parent the consume span on the trace context captured at publish time, so the after-commit
        // consumers stay in the publishing operation's trace despite running on the pump's thread.
        var eventName = envelope.EventType.Name;
        using var activity = EventTelemetry.Source.HasListeners()
            ? EventTelemetry.Source.StartActivity($"consume {eventName}", ActivityKind.Internal, envelope.TraceParent)
            : null;
        if (activity is not null) {
            activity.SetTag("messaging.event.type", eventName);
            activity.SetTag("messaging.event.plane", "integration");
            activity.SetTag("messaging.correlation_id", envelope.Context.CorrelationId);
        }

        await using var scope = _scopeFactory.CreateAsyncScope();

        // Enter the publisher's tenant, so a consumer reads and writes where the event was published (under a store
        // per tenant, the tenant's store), as the outbox's delivery does (ADR-0166).
        using var tenant = envelope.TenantId is { } tenantId
            ? scope.ServiceProvider.GetService<ITenantContext>()?.Scope(tenantId)
            : null;

        // Seed the delivered message id as the scope's idempotency key so the inbox decorator on handler-form
        // consumers (ADR-0022) claims per (consumer, message). Soft-resolved: without AddElarionIdempotency the
        // seam is absent and consumers simply run un-deduped, exactly as before the inbox existed.
        if (envelope.Context.MessageId is { } messageId)
            scope.ServiceProvider.GetService<IIdempotencyKeySeed>()?.Seed(messageId.ToString("N"));

        foreach (var descriptor in subscribers) {
            var startTimestamp = Stopwatch.GetTimestamp();
            try {
                await descriptor.InvokeAsync!(scope.ServiceProvider, envelope.Event, envelope.Context, ct)
                    .ConfigureAwait(false);
                EventTelemetry.RecordConsumer(
                    eventName, descriptor.ServiceType.Name, "ok",
                    Stopwatch.GetElapsedTime(startTimestamp));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw;
            }
            catch (Exception ex) {
                EventTelemetry.RecordConsumer(
                    eventName, descriptor.ServiceType.Name, "exception",
                    Stopwatch.GetElapsedTime(startTimestamp));
                activity?.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection {
                    { "exception.type", ex.GetType().FullName },
                    { "exception.message", ex.Message },
                    { "messaging.consumer", descriptor.ServiceType.Name }
                }));
                activity?.SetStatus(ActivityStatusCode.Error, "One or more integration event consumers failed.");
                _logger.LogError(
                    ex,
                    "Integration event consumer '{Consumer}' failed for event '{Event}' (correlation {CorrelationId}).",
                    descriptor.ServiceType,
                    envelope.EventType,
                    envelope.Context.CorrelationId);
            }
        }
    }
}
