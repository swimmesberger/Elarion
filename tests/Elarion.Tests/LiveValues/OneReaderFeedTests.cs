using System.Collections.Concurrent;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Journals;
using Elarion.Coordination.PostgreSql;
using Elarion.Journals;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.LiveValues;

/// <summary>
/// A source that allows one reader (spec 0157, SC-001): the holder of a role lease reads it and appends what each symbol did to
/// a journal, and pages on every node follow the journal.
/// </summary>
[Trait("Category", "Integration")]
public sealed class OneReaderFeedTests(FeedFixture fixture) : IClassFixture<FeedFixture> {
    [Fact]
    public async Task Spec0157_SC001_APageThatGoesFromNodeToNode_GetsEveryValueOnce_AlsoWhenTheReaderOfTheSourceDies() {
        await using var first = await fixture.StartNodeAsync(null);
        await using var second = await fixture.StartNodeAsync(first);
        await using var third = await fixture.StartNodeAsync(first);
        FeedNode[] nodes = [first, second, third];

        using var closed = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        // Each symbol on every node, and one page per symbol that changes the node all the time.
        var pages = FeedNode.Symbols.SelectMany(symbol => (Page[])[
            .. nodes.Select(node => new Page(symbol, [node])), new Page(symbol, nodes) { MovesAfter = 2 }
        ]).ToArray();
        var reading = Task.WhenAll(pages.Select(page => page.ReadAsync(closed.Token)));

        var holder = await HolderAsync(nodes, null);
        await Wait.UntilAsync(() => Task.FromResult(nodes.Sum(static node => node.Appended.Count) >= 30));
        await holder.KillAsync();
        var next = await HolderAsync(nodes, holder);
        await Wait.UntilAsync(() => Task.FromResult(next.Appended.Count >= 30));
        foreach (var node in nodes) await node.StopFeedAsync();

        // What the two readers of the source appended, by symbol. What the source said between them, nobody read.
        var written = nodes.SelectMany(static node => node.Appended).ToLookup(static entry => entry.Symbol);
        long[] ValuesOf(string symbol) {
            return [.. written[symbol].SelectMany(static entry => entry.Ticks).Select(static tick => tick.Seq).Order()];
        }

        await Wait.UntilAsync(() => pages.All(page => page.Seen.LastOrDefault() == ValuesOf(page.Symbol)[^1] || page.StoodAt(holder)),
            describe: () => string.Join("; ", pages.Where(page => !page.StoodAt(holder)).Select(page =>
                $"{page.Symbol} {(page.MovesAfter is null ? "stays" : "moves")}: {page.Seen.Count} of {ValuesOf(page.Symbol).Length}, last {page.Seen.LastOrDefault()} of {ValuesOf(page.Symbol)[^1]}")));
        await closed.CancelAsync();
        await reading;

        foreach (var symbol in FeedNode.Symbols) {
            var values = ValuesOf(symbol);
            Assert.Equal(values.Distinct(), values);
            foreach (var page in pages.Where(page => page.Symbol == symbol && !page.StoodAt(holder))) Assert.Equal(values, page.Seen);
        }

        // Another reader of the source is nothing a page notices: those that stay on a living node never connected again.
        Assert.All(pages.Where(page => page.MovesAfter is null && !page.StoodAt(holder)), static page => Assert.Equal(1, page.Connections));

        Assert.NotSame(holder, next);
    }

    private static async Task<FeedNode> HolderAsync(FeedNode[] nodes, FeedNode? besides) {
        FeedNode? holder = null;
        await Wait.UntilAsync(() => Task.FromResult((holder = nodes.FirstOrDefault(node => node != besides && node.Lease.IsHeld)) is not null));
        return holder!;
    }
}

public sealed class FeedFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        LiveValuesTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddElarionQueues();
        services.AddElarionJournals(configure: static options => options.PollingInterval = TimeSpan.FromMilliseconds(50));
        services.AddElarionPostgreSqlRoleLease(static options => {
            options.RoleName = FeedNode.Role;
            options.LeaseDuration = TimeSpan.FromSeconds(4);
            options.HeldSafetyMargin = TimeSpan.FromSeconds(1);
            options.RenewInterval = TimeSpan.FromMilliseconds(500);
        });
    }

    /// <summary>A node that looks for the role and reads the source while it holds it.</summary>
    internal async Task<FeedNode> StartNodeAsync(FeedNode? of) {
        var node = new FeedNode(of is null ? await CreateHostAsync(StoreHost.Sql) : CreatePeer(of.Host));
        await node.StartAsync();
        return node;
    }
}

/// <summary>One process of the application, which a test can kill.</summary>
internal sealed class FeedNode(StoreTestHost host) : IAsyncDisposable {
    public const string Role = "market-feed";
    public static readonly string[] Symbols = ["ELN", "ACME", "INIT", "UMBR", "WAYN"];
    private static readonly TimeSpan Slot = TimeSpan.FromMilliseconds(50);
    private readonly CancellationTokenSource _alive = new();
    private readonly CancellationTokenSource _feeds = new();
    private Task _renewing = Task.CompletedTask;
    private Task _feeding = Task.CompletedTask;

    public StoreTestHost Host => host;
    public ConcurrentQueue<QuoteTicks> Appended { get; } = new();
    public CancellationToken Alive => _alive.Token;
    public PostgreSqlRoleLease Lease { get; } = (PostgreSqlRoleLease)host.Services.GetRequiredKeyedService<IRoleLease>(Role);
    private JournalWorker Worker => host.Services.GetRequiredService<JournalWorker>();

    public async Task StartAsync() {
        await Worker.StartAsync(CancellationToken.None);
        _renewing = Task.Run(RenewAsync);
        _feeding = Task.Run(FeedAsync);
    }

    // The heartbeat of the lease, without the release at the end that a killed process does not get to.
    private async Task RenewAsync() {
        while (!_alive.IsCancellationRequested) {
            try {
                await Lease.TryAcquireOrRenewAsync(_alive.Token);
                await Task.Delay(200, _alive.Token);
            }
            catch (Exception) when (_alive.IsCancellationRequested) {
                // It is dead.
            }
        }
    }

    // The source counts its values, one each 50 ms, whoever reads it.
    private async Task FeedAsync() {
        long? last = null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_alive.Token, _feeds.Token);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try {
            while (await timer.WaitForNextTickAsync(stop.Token)) {
                var now = DateTimeOffset.UtcNow.Ticks / Slot.Ticks;
                if (!Lease.IsHeld) {
                    last = null;
                    continue;
                }

                var from = last + 1 ?? now;
                QuoteTicks[] entries = [
                    .. Symbols.Select(symbol => new QuoteTicks(symbol,
                        [.. Enumerable.Range(0, (int)(now - from + 1)).Select(offset => new QuoteTick(from + offset, 100m + (from + offset) % 7))]))
                ];
                await using var scope = host.Services.CreateAsyncScope();
                // Once begun it commits, so the test knows what is in the journal when the node dies.
                await scope.ServiceProvider.GetRequiredService<IJournal<QuoteTicks>>().AppendManyAsync(entries, CancellationToken.None);
                foreach (var entry in entries) Appended.Enqueue(entry);
                last = now;
            }
        }
        catch (OperationCanceledException) {
            // The node is dead, or the test has enough values.
        }
    }

    /// <summary>Ends the reading of the source; the last entry is committed then.</summary>
    public async Task StopFeedAsync() {
        await _feeds.CancelAsync();
        await _feeding;
    }

    /// <summary>Ends the process as a crash does: nothing is released, and its pages lose their connection.</summary>
    public async Task KillAsync() {
        Worker.Crash();
        await _alive.CancelAsync();
        await Task.WhenAll(_renewing, _feeding);
    }

    public async ValueTask DisposeAsync() {
        await KillAsync();
        await host.DisposeAsync();
        _alive.Dispose();
        _feeds.Dispose();
    }
}

/// <summary>A page that follows one symbol and goes on where it was, at the next of its nodes.</summary>
internal sealed class Page(string symbol, FeedNode[] nodes) {
    private readonly ConcurrentQueue<long> _seen = new();

    public string Symbol => symbol;
    public IReadOnlyCollection<long> Seen => _seen;

    /// <summary>After how many entries it goes to the next node; never when not set. A time would keep a slow machine from any entry.</summary>
    public int? MovesAfter { get; init; }

    /// <summary>How often it asked a node for the values.</summary>
    public int Connections { get; private set; }

    /// <summary>Whether it only knows the node.</summary>
    public bool StoodAt(FeedNode node) {
        return nodes is [var only] && only == node;
    }

    public async Task ReadAsync(CancellationToken closed) {
        long? after = null;
        for (var turn = 0; !closed.IsCancellationRequested; turn++) {
            var node = nodes[turn % nodes.Length];
            if (node.Alive.IsCancellationRequested) {
                if (StoodAt(node)) return;
                continue;
            }

            using var connection = CancellationTokenSource.CreateLinkedTokenSource(closed, node.Alive);
            try {
                Connections++;
                await using var scope = node.Host.Services.CreateAsyncScope();
                var entries = await scope.ServiceProvider.GetRequiredService<IJournalReader<QuoteTicks>>()
                    .ReadAsync(new JournalReadOptions { Key = symbol, After = after, Start = JournalStart.Beginning }, connection.Token);
                Assert.True(entries.IsSuccess, entries.IsSuccess ? null : entries.Error.Message);
                var read = 0;
                await foreach (var entry in entries.Value.WithCancellation(connection.Token)) {
                    after = entry.Number;
                    foreach (var tick in entry.Value?.Ticks ?? []) _seen.Enqueue(tick.Seq);
                    if (++read == MovesAfter) break;
                }
            }
            catch (OperationCanceledException) when (connection.IsCancellationRequested) {
                // On to the next node.
            }
        }
    }
}
