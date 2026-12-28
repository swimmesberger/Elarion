using Elarion.Abstractions.ClientEvents;
using Elarion.Actors;
using Elarion.Streams;

namespace LiveQuotes.Api.Modules.Market.Actors;

/// <summary>
/// One symbol's live quote — the actor "shape 2" from the
/// <see href="https://elarion.wimmesberger.dev/docs/concepts/actors">actors concept doc</see>: hot,
/// ephemeral, loss-tolerant in-memory state where a database write per tick would be pure overhead.
/// The mailbox is the whole concurrency story: feed ticks and any other input are applied one turn at a
/// time, first come first served, with no locks in this class.
/// </summary>
/// <remarks>
/// <para>
/// <b>Nothing is stored.</b> The state is transient by contract: after a restart, old
/// prices are worth nothing — the feed re-primes every symbol within a tick interval (a real vendor feed
/// does the same with its snapshot-then-increments protocol). A row per tick would only add write load for
/// data whose durability nobody wants.
/// </para>
/// <para>
/// <b>Conflation is the actor's second job.</b> No dashboard needs every tick; the actor keeps the true
/// current value on every turn but publishes at most one client event per
/// <see cref="PublishInterval"/> per symbol — latest value wins. That bounds the SSE volume to
/// human-readable rates no matter how hot the feed runs, and it needs no timer: the tick stream itself
/// drives the clock.
/// </para>
/// <para>
/// <b>On several nodes each has its own actor per symbol</b>, fed by its own subscription to the feed. An actor
/// lives in one process, and here that is what is wanted: a browser is served by the node it reached.
/// </para>
/// </remarks>
[Actor]
public sealed class StockQuoteActor(
    IActorContext<string> context,
    IClientEventPublisher clientEvents,
    IClientEventInterest interest,
    TimeProvider timeProvider) : IActorLifecycle {
    /// <summary>Minimum spacing between pushed updates per symbol (the conflation window).</summary>
    public static readonly TimeSpan PublishInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>Resumable window for <see cref="Watch"/>: a reconnect within the last 256 ticks is gap-free.</summary>
    private static readonly StreamHubOptions StreamOptions = new() { ReplayCapacity = 256 };

    // The ordered tier (ADR-0052) next to the conflated client-event hints: every accepted tick, in
    // order, with completion — for the consumer that wants the full sequence rather than latest-wins.
    private readonly StreamHub<Quote> _stream = new(StreamOptions);

    private Quote? _current;
    private long _lastPublishTimestamp;

    public ValueTask OnActivateAsync(CancellationToken cancellationToken) {
        return ValueTask.CompletedTask;
    }

    // The stream-lifetime rule: a hub dies with its activation, so completing it here lets consumers
    // observe the end and re-subscribe (which re-activates the actor) instead of starving silently.
    // Academic in this sample — the feed keeps every actor busy, so idle passivation never fires.
    public ValueTask OnDeactivateAsync(CancellationToken cancellationToken) {
        _stream.Complete();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Applies one feed tick. Out-of-order delivery (possible when one symbol arrives over multiple
    /// feed channels) is dropped by the sequence guard — the mailbox serializes processing, the
    /// sequence number preserves the feed's order.
    /// </summary>
    public async Task Apply(QuoteTick tick, CancellationToken cancellationToken) {
        if (tick.Seq <= _current?.Seq) return;

        var change = tick.Open == 0 ? 0 : Math.Round((tick.Price - tick.Open) / tick.Open * 100m, 2);
        _current = new Quote(context.Key, tick.Price, change, tick.Seq, tick.At);

        // The ordered stream gets every accepted tick BEFORE the interest/conflation gates below —
        // full fidelity is its contract. With zero subscribers this is one ring append; the warm ring
        // is what makes a Watch reconnect resumable.
        await _stream.PublishAsync(_current, cancellationToken);

        // Lazy on the wire: nobody watching this symbol → keep the value, publish nothing. Safe to skip
        // because the subscription observer greets every new watcher with the current value — a skipped
        // publish is never a missed one. (The pull check is the simple form; the observer's
        // OnInterestChangedAsync transitions are for producers that must start/stop real work.)
        if (!interest.HasSubscribers(QuoteChanged.Topic, ClientEventScope.Resource(context.Key))) return;

        // Conflate: always keep the current value, push at most every PublishInterval.
        var now = timeProvider.GetTimestamp();
        if (_lastPublishTimestamp != 0 &&
            timeProvider.GetElapsedTime(_lastPublishTimestamp, now) < PublishInterval)
            return;

        _lastPublishTimestamp = now;
        // The ephemeral publish tier: the payload carries the value (nothing to re-query), scoped to
        // this symbol so only its watchers receive it.
        await clientEvents.PublishAsync(new QuoteChanged {
            Symbol = _current.Symbol,
            Price = _current.Price,
            ChangePercent = _current.ChangePercent,
            Seq = _current.Seq,
            At = _current.At
        }, ClientEventScope.Resource(context.Key), cancellationToken);
    }

    /// <summary>The current value: the query path (<c>GET /quotes</c>) and the subscription observer's
    /// greeting both read it through this turn.</summary>
    public Task<Quote?> GetQuote() {
        return Task.FromResult(_current);
    }

    /// <summary>
    /// The ordered stream (<c>GET /quotes/{symbol}/stream</c>): greets with the latest tick (or resumes
    /// after <paramref name="resumeAfter"/> from the replay ring), then every accepted tick in order —
    /// no conflation, no interest gate. A reader that reconnects at another node comes with a position in
    /// that node's stream and is greeted here as a new one. The attach runs as a mailbox turn; enumeration never holds the
    /// mailbox. Contrast with the conflated <c>market.quoteChanged</c> hints on <c>/events</c>.
    /// </summary>
    public IAsyncEnumerable<StreamItem<Quote>> Watch(StreamPosition? resumeAfter) {
        return _stream.SubscribeSequenced(new StreamSubscribeOptions { ResumeAfter = resumeAfter });
    }
}
