namespace LiveQuotes.Api.Modules.Market.Feed;

/// <summary>Configures the simulated feed (read from the <c>Market</c> configuration section).</summary>
public sealed class MarketFeedOptions {
    /// <summary>The default symbol set, applied when configuration names none.</summary>
    public static readonly string[] DefaultSymbols = ["ELN", "ACME", "INIT", "MBOX", "SNAP"];

    /// <summary>The symbols the feed produces.</summary>
    public string[] Symbols { get; set; } = [];

    /// <summary>Ticks produced per symbol per second. At the default the whole feed runs well past
    /// what any dashboard needs — which is the point: the actor conflates it back down.</summary>
    public int TicksPerSecondPerSymbol { get; set; } = 20;
}
