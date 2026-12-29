using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions.ClientEvents;
using Elarion.Actors;
using LiveQuotes.Api.Modules.Market;
using LiveQuotes.Api.Modules.Market.Actors;
using LiveQuotes.Api.Modules.Market.Feed;
using LiveQuotes.Api.Modules.Market.Handlers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace LiveQuotes.Tests;

/// <summary>
/// The realtime slice, Docker-free and clock-deterministic: ticks flow through the generated actor
/// registration; the pushed events land in a fake publisher; time comes from a
/// <see cref="FakeTimeProvider"/> so the conflation window is exact.
/// </summary>
public sealed class StockQuoteActorTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Conflation_PublishesAtMostOncePerWindow_LatestValueWins() {
        var time = new FakeTimeProvider();
        var published = new RecordingPublisher();
        await using var provider = BuildHost(time, published);
        var quote = provider.GetRequiredService<IActorSystem>().Get<IStockQuote>("ELN");

        // A hot burst inside one conflation window: the first tick publishes, the rest only update
        // the in-memory value.
        for (var seq = 1; seq <= 10; seq++) await quote.Apply(new QuoteTick(seq, 100m + seq, 100m, time.GetUtcNow()), Ct);

        published.Events.Should().HaveCount(1);
        published.Events[0].Price.Should().Be(101m); // the first tick's value opened the window

        // The window elapses: the next tick publishes the CURRENT value — every burst tick was
        // applied, none was lost, only the pushes were conflated.
        time.Advance(StockQuoteActor.PublishInterval + TimeSpan.FromMilliseconds(1));
        await quote.Apply(new QuoteTick(11, 250m, 100m, time.GetUtcNow()), Ct);

        published.Events.Should().HaveCount(2);
        published.Events[1].Price.Should().Be(250m);
        published.Events[1].Seq.Should().Be(11);
        published.Scopes.Should().AllSatisfy(scope => scope.Should().Be(ClientEventScope.Resource("ELN")));
    }

    [Fact]
    public async Task UnwatchedSymbol_KeepsItsValue_ButPublishesNothing() {
        var time = new FakeTimeProvider();
        var published = new RecordingPublisher();
        var interest = new FakeInterest { Watched = false };
        await using var provider = BuildHost(time, published, interest);
        var quote = provider.GetRequiredService<IActorSystem>().Get<IStockQuote>("ELN");

        await quote.Apply(new QuoteTick(1, 100m, 100m, time.GetUtcNow()), Ct);
        time.Advance(StockQuoteActor.PublishInterval + TimeSpan.FromMilliseconds(1));
        await quote.Apply(new QuoteTick(2, 110m, 100m, time.GetUtcNow()), Ct);

        // Nobody watching: the wire stays silent, the in-memory value stays current.
        published.Events.Should().BeEmpty();
        (await quote.GetQuote(Ct))!.Price.Should().Be(110m);

        // A watcher appears (the observer greets it with the current value out-of-band); publishes resume.
        interest.Watched = true;
        await quote.Apply(new QuoteTick(3, 120m, 100m, time.GetUtcNow()), Ct);
        published.Events.Should().ContainSingle().Which.Price.Should().Be(120m);
    }

    [Fact]
    public async Task OutOfOrderTicks_AreDroppedBySequenceGuard() {
        var time = new FakeTimeProvider();
        await using var provider = BuildHost(time, new RecordingPublisher());
        var quote = provider.GetRequiredService<IActorSystem>().Get<IStockQuote>("ELN");

        await quote.Apply(new QuoteTick(5, 100m, 100m, time.GetUtcNow()), Ct);
        // A stale delivery from another feed channel: lower sequence, must not win.
        await quote.Apply(new QuoteTick(3, 50m, 100m, time.GetUtcNow()), Ct);

        var current = await quote.GetQuote(Ct);
        current!.Price.Should().Be(100m);
        current.Seq.Should().Be(5);
    }

    [Fact]
    public async Task Watch_GreetsWithTheLatestTick_ThenStreamsEveryAcceptedTick_InOrder() {
        var time = new FakeTimeProvider();
        await using var provider = BuildHost(time, new RecordingPublisher());
        var quote = provider.GetRequiredService<IActorSystem>().Get<IStockQuote>("ELN");

        await quote.Apply(new QuoteTick(1, 100m, 100m, time.GetUtcNow()), Ct);
        await quote.Apply(new QuoteTick(2, 110m, 100m, time.GetUtcNow()), Ct);

        // The generated stream facade (ADR-0052): greeting = latest accepted tick, then every accepted
        // tick in order — no conflation, and the feed's sequence guard still applies before the stream.
        var observed = new List<Quote>();
        await foreach (var item in quote.Watch(null, Ct).WithCancellation(Ct)) {
            observed.Add(item.Value);
            if (observed.Count == 1) {
                await quote.Apply(new QuoteTick(3, 120m, 100m, time.GetUtcNow()), Ct);
                await quote.Apply(new QuoteTick(2, 999m, 100m, time.GetUtcNow()), Ct); // stale feed seq → dropped
                await quote.Apply(new QuoteTick(4, 130m, 100m, time.GetUtcNow()), Ct);
            }

            if (observed.Count == 3) break;
        }

        observed.Select(static q => q.Price).Should().Equal(110m, 120m, 130m);
    }

    [Fact]
    public async Task TwoNodes_StartedAtDifferentTimes_ShowTheSameQuotes() {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero));
        await using var first = BuildNode(time);
        await StartFeedAsync(first);
        await FeedReachesAsync(first, time);

        // The second node comes 90 minutes later. It saw none of the ticks before, and each has actors of its own.
        time.Advance(TimeSpan.FromMinutes(90));
        await using var second = BuildNode(time);
        await StartFeedAsync(second);
        time.Advance(TimeSpan.FromMilliseconds(50));
        await FeedReachesAsync(first, time);
        await FeedReachesAsync(second, time);

        var onFirst = await QuotesOfAsync(first);
        onFirst.Should().HaveCount(MarketFeedOptions.DefaultSymbols.Length);
        (await QuotesOfAsync(second)).Should().Equal(onFirst, "price, change, number and time come from the feed");
        onFirst.Should().Contain(quote => quote.ChangePercent != 0, "the change is against the day's opening price");
        await StopFeedAsync(first);
        await StopFeedAsync(second);
    }

    [Fact]
    public async Task Feed_ThatWakesLate_CatchesUp_WithoutAGap() {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero));
        await using var node = BuildNode(time);
        await StartFeedAsync(node);
        await FeedReachesAsync(node, time);

        var observed = new List<long>();
        await foreach (var item in node.GetRequiredService<IActorSystem>().Get<IStockQuote>("ELN").Watch(null, Ct).WithCancellation(Ct)) {
            observed.Add(item.Value.Seq);
            if (observed.Count == 1) time.Advance(TimeSpan.FromMilliseconds(500)); // ten ticks at once
            if (observed.Count == 11) break;
        }

        observed.Should().Equal(Enumerable.Range(0, 11).Select(i => observed[0] + i));
        await StopFeedAsync(node);
    }

    [Fact]
    public async Task Queries_ServeTheCurrentValue_UnprimedSymbolIsNotFound() {
        var time = new FakeTimeProvider();
        await using var provider = BuildHost(time, new RecordingPublisher());
        var actors = provider.GetRequiredService<IActorSystem>();
        await actors.Get<IStockQuote>("ELN").Apply(new QuoteTick(1, 42m, 100m, time.GetUtcNow()), Ct);

        var handler = new GetQuote(actors);
        var found = await handler.HandleAsync(new GetQuote.Query("eln"), Ct); // symbol normalization
        found.IsSuccess.Should().BeTrue();
        found.Value.Quote.Price.Should().Be(42m);

        var missing = await handler.HandleAsync(new GetQuote.Query("NOPE"), Ct);
        missing.IsSuccess.Should().BeFalse();

        var list = await new ListQuotes(actors, new MarketFeedOptions { Symbols = ["ELN", "NOPE"] })
            .HandleAsync(new ListQuotes.Query(), Ct);
        list.Value.Quotes.Should().ContainSingle().Which.Symbol.Should().Be("ELN");
    }

    // What the host composes of the module, with the feed.
    private static ServiceProvider BuildNode(FakeTimeProvider time) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<IClientEventPublisher>(new RecordingPublisher());
        services.AddSingleton<IClientEventInterest>(new FakeInterest { Watched = true });
        MarketActorExtensions.AddMarketActors(services);
        MarketModule.ConfigureServices(services, new ConfigurationBuilder().Build());
        return services.BuildServiceProvider();
    }

    private static Task StartFeedAsync(IServiceProvider node) {
        return node.GetServices<IHostedService>().OfType<BackgroundService>().Single().StartAsync(Ct);
    }

    private static Task StopFeedAsync(IServiceProvider node) {
        return node.GetServices<IHostedService>().OfType<BackgroundService>().Single().StopAsync(Ct);
    }

    // The feed runs on its own task, so its last tick for the time that is set arrives a moment later.
    private static async Task FeedReachesAsync(IServiceProvider node, FakeTimeProvider time) {
        var latest = node.GetRequiredService<SimulatedVendor>().LatestAt(time.GetUtcNow());
        while ((await QuotesOfAsync(node)) is var quotes
               && (quotes.Count < MarketFeedOptions.DefaultSymbols.Length || quotes.Any(quote => quote.Seq != latest)))
            await Task.Delay(5, Ct);
    }

    private static async Task<IReadOnlyList<Quote>> QuotesOfAsync(IServiceProvider node) {
        var answer = await new ListQuotes(node.GetRequiredService<IActorSystem>(), node.GetRequiredService<MarketFeedOptions>())
            .HandleAsync(new ListQuotes.Query(), Ct);
        return answer.Value.Quotes;
    }

    private static ServiceProvider BuildHost(
        FakeTimeProvider time, RecordingPublisher publisher, FakeInterest? interest = null) {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<IClientEventPublisher>(publisher);
        services.AddSingleton<IClientEventInterest>(interest ?? new FakeInterest { Watched = true });
        // The generated per-module registration — the same wiring the host's AddElarion composes.
        MarketActorExtensions.AddMarketActors(services);
        return services.BuildServiceProvider();
    }

    private sealed class FakeInterest : IClientEventInterest {
        public bool Watched { get; set; }

        public bool HasSubscribers(string topic, ClientEventScope scope) {
            return Watched;
        }
    }

    private sealed class RecordingPublisher : IClientEventPublisher {
        private readonly ConcurrentQueue<(QuoteChanged Event, ClientEventScope Scope)> _events = new();

        public IReadOnlyList<QuoteChanged> Events => [.. _events.Select(e => e.Event)];

        public IReadOnlyList<ClientEventScope> Scopes => [.. _events.Select(e => e.Scope)];

        public ValueTask PublishAsync<TEvent>(TEvent @event, ClientEventScope scope, CancellationToken ct = default)
            where TEvent : class, IClientEvent {
            _events.Enqueue(((QuoteChanged)(object)@event, scope));
            return ValueTask.CompletedTask;
        }
    }
}
