using Elarion.Abstractions;
using Elarion.Abstractions.DependencyInjection;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Scheduling;

namespace Elarion.Tests.Timers;

// The example of the pages "Schedules and node timers" and "Work that runs later", so a test runs what they show.

/// <summary>The module of the timer the tests of ADR-0324 run.</summary>
[AppModule("TimerTests")]
public static partial class TimerTestsModule;

/// <summary>What an application keeps in memory.</summary>
public sealed record PriceList(int Version);

/// <summary>Where the price list comes from; an application registers it per scope, since it reads the database.</summary>
public interface IPriceLists {
    /// <summary>Loads the current list.</summary>
    Task<PriceList> LoadAsync(CancellationToken ct);
}

/// <summary>Keeps the list for every reader of the process.</summary>
[Service(Scope = ServiceScope.Singleton)]
public sealed class PriceListCache {
    /// <summary>The list of the last run.</summary>
    public PriceList? Current { get; private set; }

    /// <summary>Loads it again.</summary>
    [NodeTimer("5m")]
    public async Task RefreshAsync([FromServices] IPriceLists lists, CancellationToken ct) => Current = await lists.LoadAsync(ct);
}
