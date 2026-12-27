using Elarion.Abstractions.ClientEvents;
using Microsoft.Extensions.Logging;

namespace Elarion.ClientEventFeeds;

/// <summary>The window and the limits a <see cref="ClientEventFeed{TKey, TChange, TEvent}"/> holds changes by.</summary>
internal static class ClientEventFeedLimits {
    /// <summary>How long a feed keeps the last change of each key before it publishes: a quarter of a second.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMilliseconds(250);

    /// <summary>How many keys of one audience may change in a window before it is told to read again: 50.</summary>
    public const int MostChanges = 50;

    /// <summary>How many changes a feed holds in all, over every audience.</summary>
    public const int MostHeld = 5_000;
}

/// <summary>
/// Publishes changes as a client event on this node, merged per key and audience in a short window, without ever making
/// the caller wait (spec 0082, FR-028, FR-044, FR-045), compiled into each package that has such an event: the job store's
/// <c>jobs.changed</c>, which the workflow store's <c>workflows.changed</c> (spec 0083, FR-046) shares, and the devices'
/// <c>devices.changed</c> (spec 0120, FR-039).
/// </summary>
/// <remarks>
/// <para>
/// <b>The caller's side.</b> <see cref="Changed"/> takes a lock for the length of a dictionary write and returns; the
/// first change of a quiet window starts the send on a pool thread, without the caller's execution context. Nothing it
/// does throws to a caller, and a publish that fails is logged at the debug level: a client event is a hint.
/// </para>
/// <para>
/// <b>The window.</b> The send waits <see cref="ClientEventFeedLimits.Window"/> (a quarter of a second, on the
/// application's clock) from the first change, then publishes the last change of each key once per audience. An audience
/// is a tenant, or the subscribers in no tenant. When more than <see cref="ClientEventFeedLimits.MostChanges"/> keys of one
/// audience changed in the window, that audience gets one event that names nothing instead (<see cref="ReadAgain"/>), and
/// the other audiences their events as usual. Changes made while a send publishes wait for the next window.
/// </para>
/// <para>
/// <b>Memory.</b> At most <see cref="ClientEventFeedLimits.MostChanges"/> changes per audience are held, and
/// <see cref="ClientEventFeedLimits.MostHeld"/> in all: an audience that would hold more is told to read again. An
/// audience that overflowed holds nothing but its mark.
/// </para>
/// <para>
/// <b>Off.</b> The feed is off, and <see cref="Changed"/> returns at once, when the host has no
/// <see cref="IClientEventPublisher"/>, or its topics do not include <typeparamref name="TEvent"/> (its module is switched
/// off). It does not ask <see cref="IClientEventInterest"/>: interest is a node's own, and on PostgreSQL the subscribers of
/// a change may be on another node.
/// </para>
/// </remarks>
/// <typeparam name="TKey">What the changes are merged by: the last change of a key in a window is the one published.</typeparam>
/// <typeparam name="TChange">One change, with its audience.</typeparam>
/// <typeparam name="TEvent">The client event a change is published as.</typeparam>
internal abstract class ClientEventFeed<TKey, TChange, TEvent> : IAsyncDisposable, IDisposable
    where TKey : notnull
    where TEvent : class, IClientEvent {
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(5);

    private readonly IClientEventPublisher? _publisher;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private Dictionary<ClientEventScope, Audience> _pending = [];
    private int _held;
    private Task _sending = Task.CompletedTask;
    private Task _window = Task.CompletedTask;
    private bool _sendRunning;
    private bool _disposed;

    /// <param name="services">The host's services, where the client events are looked for.</param>
    /// <param name="time">The application's clock, for the window.</param>
    /// <param name="logger">Where a failed publish is noted.</param>
    protected ClientEventFeed(IServiceProvider services, TimeProvider time, ILogger logger) {
        _time = time;
        _logger = logger;
        // FR-045: both optional. The topic is its module's; without it a publish would fail at every change.
        if (services.GetService(typeof(IClientEventPublisher)) is IClientEventPublisher publisher
            && services.GetService(typeof(ClientEventTopicManifest)) is ClientEventTopicManifest manifest
            && manifest.Topics.Any(static topic => topic.EventType == typeof(TEvent)))
            _publisher = publisher;
    }

    /// <summary>Whether the feed publishes: the host has client events and the feed's topic.</summary>
    public bool IsActive => _publisher is not null;

    /// <summary>The send under way, or a completed task: the tests wait for it.</summary>
    internal Task Sending {
        get {
            lock (_gate) return _sending;
        }
    }

    /// <summary>The event that names nothing and tells an audience to read again.</summary>
    protected abstract TEvent ReadAgain { get; }

    /// <summary>The key a change is merged by.</summary>
    protected abstract TKey KeyOf(TChange change);

    /// <summary>
    /// Who is told of a change: the tenant it is published for, or <see langword="null"/> for none, and whether the
    /// subscribers in no tenant are told as well.
    /// </summary>
    protected abstract (string? Tenant, bool NoTenant) AudienceOf(TChange change);

    /// <summary>The client event of a change.</summary>
    protected abstract TEvent ToEvent(TChange change);

    /// <summary>
    /// A change that committed: held for the window, merged with later changes of its key, and published. Never waits
    /// and never throws.
    /// </summary>
    public void Changed(TChange change) {
        if (_publisher is null) return;

        var key = KeyOf(change);
        var (tenant, noTenant) = AudienceOf(change);
        lock (_gate) {
            if (_disposed) return;

            if (tenant is not null) HoldLocked(ClientEventScope.Tenant(tenant), key, change);
            if (noTenant || tenant is null) HoldLocked(ClientEventScope.NoTenant, key, change);
            if (_sendRunning) return;

            _sendRunning = true;
            // The window counts from this change, however late the pool starts the send: its timer starts here.
            _window = Task.Delay(ClientEventFeedLimits.Window, _time, _stop.Token);
            using (ExecutionContext.SuppressFlow()) _sending = Task.Run(SendLoopAsync);
        }
    }

    /// <summary>Stops the feed: what it holds is dropped, and a send under way is cancelled and waited for.</summary>
    public async ValueTask DisposeAsync() {
        Task sending;
        lock (_gate) {
            if (_disposed) return;

            _disposed = true;
            sending = _sending;
            _pending = [];
            _held = 0;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        // The loop catches what it throws; the wait is for a publish that is on its way.
        await Task.WhenAny(sending, Task.Delay(StopWait, TimeProvider.System, CancellationToken.None))
            .ConfigureAwait(false);
    }

    /// <summary>Stops the feed: what it holds is dropped, and a send under way is cancelled.</summary>
    public void Dispose() {
        lock (_gate) {
            if (_disposed) return;

            _disposed = true;
            _pending = [];
            _held = 0;
        }

        _stop.Cancel();
    }

    private void HoldLocked(ClientEventScope scope, TKey key, TChange change) {
        if (!_pending.TryGetValue(scope, out var audience)) {
            audience = new Audience();
            _pending[scope] = audience;
        }

        if (audience.Changes is not { } changes) return;

        if (changes.ContainsKey(key)) {
            changes[key] = change;
            return;
        }

        if (changes.Count < ClientEventFeedLimits.MostChanges && _held < ClientEventFeedLimits.MostHeld) {
            changes[key] = change;
            _held++;
            return;
        }

        // FR-044: more keys than one window tells one by one; the audience reads again, and holds nothing more.
        _held -= changes.Count;
        audience.Changes = null;
    }

    private async Task SendLoopAsync() {
        while (true) {
            Task window;
            lock (_gate) window = _window;
            try {
                await window.ConfigureAwait(false);
            }
            catch (OperationCanceledException) {
                lock (_gate) _sendRunning = false;
                return;
            }

            Dictionary<ClientEventScope, Audience> batch;
            lock (_gate) {
                if (_pending.Count == 0 || _stop.IsCancellationRequested) {
                    _sendRunning = false;
                    return;
                }

                batch = _pending;
                _pending = [];
                _held = 0;
            }

            foreach (var (scope, audience) in batch) {
                if (audience.Changes is not { } changes) {
                    await PublishAsync(ReadAgain, scope, default, named: false).ConfigureAwait(false);
                    continue;
                }

                foreach (var (key, change) in changes)
                    await PublishAsync(ToEvent(change), scope, key, named: true).ConfigureAwait(false);
            }

            // The changes made while this send published wait a window of their own; without any the send ends.
            lock (_gate) {
                if (_pending.Count == 0 || _stop.IsCancellationRequested) {
                    _sendRunning = false;
                    return;
                }

                _window = Task.Delay(ClientEventFeedLimits.Window, _time, _stop.Token);
            }
        }
    }

    private async Task PublishAsync(TEvent @event, ClientEventScope scope, TKey? key, bool named) {
        if (_stop.IsCancellationRequested) return;

        try {
            await _publisher!.PublishAsync(@event, scope, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) {
            // Stopping: what was not published is dropped.
        }
        catch (Exception ex) {
            // FR-045: a client event is a hint; the page reads again when it reconnects or is refreshed.
            if (named)
                _logger.LogDebug(ex, "The client event {Event} of {Key} could not be published.", typeof(TEvent).Name, key);
            else
                _logger.LogDebug(ex, "The client event {Event} that tells to read again could not be published.",
                    typeof(TEvent).Name);
        }
    }

    // The changes held for one audience in the window, or none once it overflowed and reads again.
    private sealed class Audience {
        public Dictionary<TKey, TChange>? Changes { get; set; } = [];
    }
}
