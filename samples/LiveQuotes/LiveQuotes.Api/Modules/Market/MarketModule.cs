using Elarion.Abstractions.Modules;
using LiveQuotes.Api.Modules.Market.Feed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LiveQuotes.Api.Modules.Market;

/// <summary>
/// The market-data module. Everything realtime lives under it — the actors, the feed, the client-event
/// topic, the query handlers — and every node runs all of it.
/// </summary>
[AppModule("Market")]
public static partial class MarketModule {
    /// <summary>Non-generated registrations: the simulated feed and its options.</summary>
    public static void ConfigureServices(IServiceCollection services, IConfiguration configuration) {
        var section = configuration.GetSection("Market");
        var symbols = section.GetSection(nameof(MarketFeedOptions.Symbols))
            .GetChildren()
            .Select(child => child.Value)
            .OfType<string>()
            .ToArray();
        var options = new MarketFeedOptions {
            Symbols = symbols.Length > 0 ? symbols : MarketFeedOptions.DefaultSymbols,
            TicksPerSecondPerSymbol =
                int.TryParse(section[nameof(MarketFeedOptions.TicksPerSecondPerSymbol)], out var rate)
                    ? rate
                    : new MarketFeedOptions().TicksPerSecondPerSymbol
        };

        services.AddSingleton(options);
        services.AddSingleton<SimulatedVendor>();
        // The feed is a host-managed hosted service (never a fire-and-forget loop): it owns the
        // upstream connection and pumps ticks into the actors for the process lifetime.
        services.AddHostedService<MarketFeedService>();
    }
}
