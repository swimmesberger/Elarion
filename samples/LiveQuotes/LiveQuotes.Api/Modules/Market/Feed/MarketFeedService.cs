using Elarion.Actors;
using LiveQuotes.Api.Modules.Market.Actors;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LiveQuotes.Api.Modules.Market.Feed;

/// <summary>
/// The feed. In a real system this class owns the vendor connection — the proprietary TCP client, the
/// login/heartbeat, the snapshot-then-increments protocol — and it and <see cref="SimulatedVendor"/> are the <b>only</b>
/// files that would change: parse a tick, call the typed facade.
/// </summary>
/// <remarks>
/// <para>
/// <b>Every node reads the feed</b>, because the vendor gives each subscriber the same. So the actors of each node have the
/// same quotes, a browser gets them from whichever node it reaches, and no node has to know of another one. A source that
/// allows one connection for the whole application needs another shape; the README says which.
/// </para>
/// <para>
/// <b>Ticks are in-process facade calls, deliberately not integration events.</b> The durable bus
/// writes every event to the database — exactly the per-tick write load this design exists to avoid — and hands each to
/// one node, while here every node needs all of them. Integration events are for durable business facts; a market tick is none.
/// </para>
/// <para>
/// Each tick carries the vendor's sequence number: the actor's mailbox serializes processing, and the number lets the actor
/// drop anything delivered out of order.
/// </para>
/// </remarks>
internal sealed class MarketFeedService(
    IActorSystem actors,
    SimulatedVendor vendor,
    MarketFeedOptions options,
    TimeProvider timeProvider,
    ILogger<MarketFeedService> logger) : BackgroundService {
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        logger.LogInformation(
            "Simulated market feed: {Symbols} at {Rate} ticks/s each.",
            string.Join(", ", options.Symbols), options.TicksPerSecondPerSymbol);

        using var timer = new PeriodicTimer(vendor.Interval, timeProvider);
        var next = vendor.LatestAt(timeProvider.GetUtcNow());
        do {
            var latest = vendor.LatestAt(timeProvider.GetUtcNow());
            // A timer that fired late catches up. After a longer pause the feed goes on from a second ago, as a vendor's does.
            for (next = Math.Max(next, latest - options.TicksPerSecondPerSymbol); next <= latest; next++)
                foreach (var symbol in options.Symbols)
                    await actors.Get<IStockQuote>(symbol).Apply(vendor.TickOf(symbol, next), stoppingToken).ConfigureAwait(false);
        } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
