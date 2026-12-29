namespace LiveQuotes.Api.Modules.Market.Feed;

/// <summary>
/// The market-data vendor this sample has none of. What matters for the design is one property real vendors have: <b>every
/// subscriber gets the same feed</b>, with the vendor's own numbers. So a tick is a function of the symbol and the time, and
/// two nodes that ask show the same price under the same number, whenever each of them started.
/// </summary>
public sealed class SimulatedVendor(MarketFeedOptions options) {
    // Numbers count from here on every node.
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The time between two ticks of a symbol.</summary>
    public TimeSpan Interval { get; } = TimeSpan.FromSeconds(1.0 / Math.Max(1, options.TicksPerSecondPerSymbol));

    /// <summary>The number of the newest tick at a time.</summary>
    public long LatestAt(DateTimeOffset now) {
        return (now - Start).Ticks / Interval.Ticks;
    }

    /// <summary>The tick of a symbol with a number.</summary>
    public QuoteTick TickOf(string symbol, long seq) {
        var at = Start + seq * Interval;
        // The trading day of this market is the day in UTC, and its first tick the opening price.
        var opening = LatestAt(new DateTimeOffset(at.UtcDateTime.Date, TimeSpan.Zero));
        return new QuoteTick(seq, PriceOf(symbol, seq), PriceOf(symbol, opening), at);
    }

    // Slow and quick waves with a little noise, which looks enough like a market. Each symbol has its own level and phase.
    private decimal PriceOf(string symbol, long seq) {
        var seed = symbol.Aggregate(17u, static (hash, letter) => hash * 31 + letter);
        var level = 50 + seed % 200;
        var phase = seed % 628 / 100.0;
        var seconds = seq * Interval.TotalSeconds;
        var noise = (Mix((ulong)seq ^ ((ulong)seed << 32)) % 1000 / 1000.0 - 0.5) * 0.001;
        var change = 0.02 * Math.Sin(seconds / 600 + phase) + 0.006 * Math.Sin(seconds / 47 + phase * 2) + 0.001 * Math.Sin(seconds / 3 + phase * 3);
        return Math.Round(level * (decimal)(1 + change + noise), 2);
    }

    // SplitMix64: the same number for the same input in every process, which string.GetHashCode and Random are not.
    private static ulong Mix(ulong value) {
        value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9;
        value = (value ^ (value >> 27)) * 0x94D049BB133111EB;
        return value ^ (value >> 31);
    }
}
