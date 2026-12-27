using System.Net;
using Elarion.Abstractions;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Elarion.AspNetCore;
using Elarion.Journals;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Journals;

[Trait("Category", "Integration")]
public sealed class PostgreSqlJournalStreamTests(JournalFixture fixture) : JournalStreamScenarios, IClassFixture<JournalFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override Task<JournalNode> StartAsync(bool start = true, Action<IServiceCollection>? services = null) {
        return fixture.StartAsync(start: start, services: services);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0124_FR009_AnEntry_ReachesAStreamOnAnotherNode_WithoutAPoll(bool writerHasAWorker) {
        await using var writer = await fixture.StartAsync(start: writerHasAWorker);
        await using var web = await fixture.JoinAsync(writer, false);
        await using var stream = await JournalStream.OpenAsync(web, new JournalReadOptions { Key = "a" });
        await stream.UntilAsync(static items => items.Count == 1);
        // No poll helps from here on.
        writer.Options.PollingInterval = web.Options.PollingInterval = TimeSpan.FromMinutes(5);
        await Task.Delay(300, Ct);

        for (var number = 1; number <= 3; number++) {
            await writer.AppendAsync(new OrderPaid("a", number));
            await stream.UntilAsync(_ => stream.Values.Count == number);
        }

        Assert.Equal([1, 2, 3], stream.Values);
    }

    [Fact]
    public async Task Spec0124_SC001_ABrowserThatGoesFromNodeToNode_GetsEveryEntryOfItsKeyOnce() {
        await using var first = await fixture.StartAsync();
        await using var second = await fixture.JoinAsync(first, false);
        var writing = Task.WhenAll(Enumerable.Range(0, 4).Select(writer => Task.Run(async () => {
            for (var number = 1; number <= 150; number++) await first.AppendAsync(new OrderPaid($"k{writer % 2}", writer * 1000 + number));
        })));

        List<int> got = [];
        long? after = null;
        for (var round = 0; got.Count < 300 && round < 1000; round++) {
            await using var stream = await JournalStream.OpenAsync(round % 2 == 0 ? first : second,
                new JournalReadOptions { Key = "k0", After = after, Start = JournalStart.Beginning });
            await stream.UntilAsync(items => stream.Values.Count > 0 || items.Count > 1);
            await Task.Delay(Random.Shared.Next(30), Ct);
            foreach (var (number, value) in stream.Items) {
                after = number;
                if (value is { } entry) got.Add(entry.Number);
            }
        }

        await writing;
        Assert.Equal(300, got.Count);
        Assert.Equal(got.Count, got.Distinct().Count());
        // Two sides wrote the key; each one's entries come in the order of its commits.
        foreach (var side in got.GroupBy(static number => number / 1000)) Assert.Equal(side.Order(), side);
    }

    [Fact]
    public async Task Spec0124_FR004_AStream_AnswersTheEntriesOfTheCallersTenant() {
        await using var node = await fixture.StartAsync(services: static services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
        });
        foreach (var (tenant, number) in new[] { ("acme", 1), ("globex", 2), (null, 3), ("acme", 4) }) {
            await using var scope = node.Host.CreateScope();
            using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
            await scope.Get<IJournal<OrderEntry>>().AppendAsync(new OrderPaid("same", number), Ct);
        }

        foreach (var (tenant, expected) in new[] { ("acme", new[] { 1, 4 }), ("globex", [2]), (null, [3]), ("*", [1, 2, 3, 4]) })
            foreach (var key in new[] { "same", null }) {
                await using var stream = await JournalStream.OpenAsync(node, new JournalReadOptions { Key = key, Start = JournalStart.Beginning }, tenant);
                await stream.UntilAsync(_ => stream.Values.Count >= expected.Length);
                await Task.Delay(100, Ct);
                Assert.Equal(expected, stream.Values);
            }
    }
}

public sealed class SqliteJournalStreamTests(JournalSqliteFixture fixture) : JournalStreamScenarios, IClassFixture<JournalSqliteFixture> {
    protected override Task<JournalNode> StartAsync(bool start = true, Action<IServiceCollection>? services = null) {
        return fixture.StartAsync(start, services);
    }
}

/// <summary>What a stream of a journal does on every database (spec 0124, FR-013).</summary>
public abstract class JournalStreamScenarios {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract Task<JournalNode> StartAsync(bool start = true, Action<IServiceCollection>? services = null);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0124_FR001_FR002_FR003_FR006_AStream_BeginsAtTheEnd_AndAnswersWhatFollowsOfItsKey(bool worker) {
        await using var node = await StartAsync(worker);
        await node.AppendAsync(new OrderPaid("a", 1));
        await node.WaitAsync(async () => {
            await using var all = await JournalStream.OpenAsync(node, new JournalReadOptions { Start = JournalStart.Beginning });
            await all.UntilAsync(_ => all.Values.Count == 1);
            return true;
        });

        await using var stream = await JournalStream.OpenAsync(node, new JournalReadOptions { Key = "a" });
        await node.AppendAsync(new OrderPaid("b", 2));
        await node.AppendAsync(new OrderPlaced("a", 3, 1m));
        await node.AppendAsync(new OrderPaid("a", 4), new OrderPaid("b", 5), new OrderPaid("a", 6));
        await stream.UntilAsync(_ => stream.Values.Count == 2);
        Assert.Equal([4, 6], stream.Values);
        Assert.Equal((1L, null), (stream.Items[0].Number, stream.Items[0].Value));

        // Someone who has the first of them goes on behind it.
        var first = stream.Items.First(static item => item.Value is not null).Number;
        await using var again = await JournalStream.OpenAsync(node, new JournalReadOptions { Key = "a", After = first });
        await again.UntilAsync(_ => again.Values.Count == 1);
        Assert.Equal([6], again.Values);
    }

    [Fact]
    public async Task Spec0124_FR001_ManyEntries_ComeOnceAndInOrder_FromPagesAndFromMemory() {
        await using var node = await StartAsync();
        await node.AppendAsync(JournalNode.Paid("a", 350));
        await using var all = await JournalStream.OpenAsync(node, new JournalReadOptions { Start = JournalStart.Beginning });
        await using var some = await JournalStream.OpenAsync(node, new JournalReadOptions { Key = "k3", Start = JournalStart.Beginning });
        await all.UntilAsync(_ => all.Values.Count == 350);
        // More than is kept in memory, at once, and then one after the other.
        await node.AppendAsync([.. Enumerable.Range(351, 2500).Select(static number => new OrderPaid($"k{number % 10}", number))]);
        for (var number = 2851; number <= 2880; number++) await node.AppendAsync(new OrderPaid($"k{number % 10}", number));
        await all.UntilAsync(_ => all.Values.Count == 2880);
        await some.UntilAsync(_ => some.Values.Count == 253);
        Assert.Equal(Enumerable.Range(1, 2880), all.Values);
        Assert.Equal(Enumerable.Range(351, 2530).Where(static number => number % 10 == 3), some.Values);
        Assert.Equal(all.Items.Select(static item => item.Number).Order(), all.Items.Select(static item => item.Number));
    }

    [Fact]
    public async Task Spec0124_FR005_APositionBehindWhatIsKept_OrBeyondTheEnd_IsRefused_AndAnOpenStreamFails() {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var node = await StartAsync(services: services => services.AddSingleton<TimeProvider>(clock));
        await node.AppendAsync(JournalNode.Paid("a", 3));
        await node.DoneAsync("order-state", "order-paid");
        await using var scope = node.Host.CreateScope();
        var reader = scope.Get<IJournalReader<OrderEntry>>();
        // It stands at the beginning, because nobody asks it for more.
        await using var slow = (await reader.ReadAsync(new JournalReadOptions { Start = JournalStart.Beginning }, Ct)).Value.GetAsyncEnumerator(Ct);
        Assert.True(await slow.MoveNextAsync());

        clock.Advance(TimeSpan.FromDays(1.1));
        await node.AppendAsync(new OrderPaid("a", 4));
        await node.DoneAsync("order-state", "order-paid");
        clock.Advance(TimeSpan.FromDays(10.1));
        await node.Worker.TidyAsync(Ct);

        foreach (var lost in new long[] { 0, 2, 5 }) {
            var refused = await reader.ReadAsync(new JournalReadOptions { After = lost }, Ct);
            Assert.False(refused.IsSuccess);
            Assert.Equal((ErrorKind.Conflict, JournalReadErrors.PositionLost), (refused.Error.Kind, refused.Error.Code));
        }

        foreach (var kept in new long[] { 3, 4 }) Assert.True((await reader.ReadAsync(new JournalReadOptions { After = kept }, Ct)).IsSuccess);
        Assert.Contains("went before the stream read them", (await Assert.ThrowsAsync<InvalidOperationException>(async () => await slow.MoveNextAsync())).Message);
    }

    [Fact]
    public async Task Spec0124_FR007_WhileOtherEntriesPass_TheStreamSaysWhereItIs() {
        await using var node = await StartAsync();
        node.Host.Services.GetRequiredService<JournalFeeds>().MarkInterval = TimeSpan.Zero;
        await using var stream = await JournalStream.OpenAsync(node, new JournalReadOptions { Key = "quiet" });
        await node.AppendAsync(JournalNode.Paid("other", 20));
        await stream.UntilAsync(static items => items[^1].Number == 20);
        Assert.Empty(stream.Values);
    }

    [Fact]
    public async Task Spec0124_FR010_FR011_StreamsShareAFeed_ThatEndsWithTheLast_AndAStoppingHostEndsThem() {
        var lifetime = new StoppedByTest();
        await using var node = await StartAsync(services: services => services.AddSingleton<IHostApplicationLifetime>(lifetime));
        var feeds = node.Host.Services.GetRequiredService<JournalFeeds>();
        await using (var one = await JournalStream.OpenAsync(node, new JournalReadOptions { Key = "a" })) {
            await using var two = await JournalStream.OpenAsync(node, new JournalReadOptions { Key = "b" });
            await node.AppendAsync(new OrderPaid("a", 1), new OrderPaid("b", 2));
            await one.UntilAsync(_ => one.Values.Count == 1);
            await two.UntilAsync(_ => two.Values.Count == 1);
            Assert.Equal(1, feeds.Count);
        }

        Assert.Equal(0, feeds.Count);
        await using var last = await JournalStream.OpenAsync(node, new JournalReadOptions());
        await last.UntilAsync(static items => items.Count == 1);
        lifetime.Stop();
        await last.Ended.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(0, feeds.Count);
    }

    [Fact]
    public async Task Spec0124_FR012_AJournalWithoutConsumers_LetsItsOldEntriesGo() {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var node = await StartAsync(services: services => {
            services.AddSingleton<TimeProvider>(clock);
            services.RemoveAll<JournalConsumerDescriptor>();
        });
        await node.AppendAsync([.. Enumerable.Range(1, 1200).Select(static number => new OrderPaid("a", number))]);
        await PassAsync(TimeSpan.FromMinutes(1), static node => CountAsync(node, 1200));
        await PassAsync(TimeSpan.FromDays(1), static node => CountAsync(node, 0));

        // The upkeep waits on the clock, so each look moves it.
        async Task PassAsync(TimeSpan step, Func<JournalNode, Task<bool>> until) {
            await node.WaitAsync(async () => {
                clock.Advance(step);
                await Task.Delay(50, Ct);
                return await until(node);
            });
        }
    }

    [Fact]
    public async Task Spec0124_FR003_AKeyOfAJournalWithoutOne_IsRefused() {
        await using var node = await StartAsync(false);
        await using var scope = node.Host.CreateScope();
        var error = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await scope.Get<IJournalReader<NoteEntry>>().ReadAsync(new JournalReadOptions { Key = "a" }, Ct));
        Assert.Contains("has no key", error.Message);
    }

    // ---- Over HTTP ----

    [Fact]
    public async Task Spec0124_FR008_ABrowser_GetsEventsWithTheirNumbers_AndGoesOnAtAnotherHost() {
        await using var node = await StartAsync();
        await using var web = await JournalWeb.StartAsync(node);
        await using (var browser = await web.OpenAsync("/orders/a")) {
            // It has a position before the first entry comes.
            Assert.Equal(["event: elarion.keepAlive", "data: ", "id: 0"], await browser.NextAsync());
            await node.AppendAsync(new OrderPaid("b", 1), new OrderPaid("a", 2));
            Assert.Equal(["data: {\"paid\":2}", "id: 2"], await browser.NextAsync());
        }

        await node.AppendAsync(new OrderPaid("a", 3), new OrderPaid("a", 4));
        await using var other = await JournalWeb.StartAsync(node);
        await using (var browser = await other.OpenAsync("/orders/a", "2")) {
            await browser.NextAsync();
            Assert.Equal(["data: {\"paid\":3}", "id: 3"], await browser.NextAsync());
        }

        await using (var browser = await other.OpenAsync("/orders/a?after=3")) {
            await browser.NextAsync();
            Assert.Equal(["data: {\"paid\":4}", "id: 4"], await browser.NextAsync());
        }
    }

    [Fact]
    public async Task Spec0124_FR005_FR008_APositionThatIsLost_IsA409_AndOneThatIsNoNumber_A400() {
        await using var node = await StartAsync();
        await using var web = await JournalWeb.StartAsync(node);
        using var lost = await web.Client.GetAsync("/orders/a?after=99", Ct);
        Assert.Equal(HttpStatusCode.Conflict, lost.StatusCode);
        Assert.Contains(JournalReadErrors.PositionLost, await lost.Content.ReadAsStringAsync(Ct));
        using var wrong = await web.Client.GetAsync("/orders/a?after=x", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
    }

    private static async Task<bool> CountAsync(JournalNode node, long count) {
        return await node.ValueAsync<long>(new SqlStatement($"SELECT count(*) FROM elarion_journal_entries")) == count
               && await node.ValueAsync<long>(new SqlStatement($"SELECT count(*) FROM elarion_journal_inbox")) == 0;
    }

    private sealed class StoppedByTest : IHostApplicationLifetime {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void Stop() {
            _stopping.Cancel();
        }

        public void StopApplication() {
            Stop();
        }
    }
}

/// <summary>A stream of the test module's orders, read until the test has seen enough. It answers what was paid.</summary>
public sealed class JournalStream : IAsyncDisposable {
    private readonly AsyncServiceScope _scope;
    private readonly CancellationTokenSource _closed = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
    private readonly Lock _lock = new();
    private readonly List<JournalItem<OrderPaid>> _items = [];

    private JournalStream(AsyncServiceScope scope) {
        _scope = scope;
    }

    public Task Ended { get; private set; } = Task.CompletedTask;

    public IReadOnlyList<JournalItem<OrderPaid>> Items {
        get {
            lock (_lock) return [.. _items];
        }
    }

    public IReadOnlyList<int> Values => [.. Items.Where(static item => item.Value is not null).Select(static item => item.Value!.Number)];

    /// <param name="node">The node that serves it.</param>
    /// <param name="options">What it reads.</param>
    /// <param name="tenant">The caller's tenant, or <c>*</c> for the system scope.</param>
    public static async Task<JournalStream> OpenAsync(JournalNode node, JournalReadOptions options, string? tenant = null) {
        var stream = new JournalStream(node.Host.Services.CreateAsyncScope());
        var services = stream._scope.ServiceProvider;
        using var entered = tenant switch {
            null => null,
            "*" => services.GetRequiredService<ITenantContext>().SystemScope(),
            _ => services.GetRequiredService<ITenantContext>().Scope(tenant)
        };
        var read = await services.GetRequiredService<IJournalReader<OrderEntry>>()
            .ReadAsync(options, static entry => entry as OrderPaid, TestContext.Current.CancellationToken);
        Assert.True(read.IsSuccess, read.IsSuccess ? null : read.Error.Message);
        stream.Ended = stream.ReadAsync(read.Value);
        return stream;
    }

    private async Task ReadAsync(IAsyncEnumerable<JournalItem<OrderPaid>> items) {
        await foreach (var item in items.WithCancellation(_closed.Token))
            lock (_lock) _items.Add(item);
    }

    public async Task UntilAsync(Func<IReadOnlyList<JournalItem<OrderPaid>>, bool> condition) {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        while (Items is not { Count: > 0 } items || !condition(items)) {
            if (Ended.IsFaulted) await Ended;
            await Task.WhenAny(Task.Delay(5, limit.Token));
            if (limit.IsCancellationRequested) Assert.Fail($"The stream has {Items.Count} items, the last of them {Items.LastOrDefault()}, and got no further.");
        }
    }

    public async ValueTask DisposeAsync() {
        await _closed.CancelAsync();
        try {
            await Ended;
        }
        catch (OperationCanceledException) {
            // The test has seen enough.
        }

        await _scope.DisposeAsync();
    }
}

/// <summary>A web host whose stream handler reads the journal at a node.</summary>
internal sealed class JournalWeb(WebApplication app) : IAsyncDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public HttpClient Client { get; } = new() {
        BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First())
    };

    public static async Task<JournalWeb> StartAsync(JournalNode node) {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        // The generated metadata of the module, which describes what the stream writes.
        builder.Services.AddSingleton(node.Host.Services.GetRequiredService<IElarionJsonSerialization>());
        builder.Services.AddElarionHttpJson();
        builder.Services.AddScoped(_ => node.Host.Services.CreateAsyncScope().ServiceProvider
            .GetRequiredService<IStreamHandler<WatchOrder.Query, JournalItem<OrderUpdate>>>());
        builder.Services.AddStreamWayIn<WatchOrder.Query, JournalItem<OrderUpdate>>();
        var app = builder.Build();
        app.MapGet("/orders/{order}", static (string order) =>
            ElarionHttpResults.ToJournalStreamResult<WatchOrder.Query, OrderUpdate>(after => new WatchOrder.Query(order, after)));
        await app.StartAsync(Ct);
        return new JournalWeb(app);
    }

    public async Task<Browser> OpenAsync(string path, string? lastEventId = null) {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (lastEventId is not null) request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        response.EnsureSuccessStatusCode();
        return new Browser(response, new StreamReader(await response.Content.ReadAsStreamAsync(Ct)));
    }

    public async ValueTask DisposeAsync() {
        Client.Dispose();
        await app.DisposeAsync();
    }

    internal sealed class Browser(HttpResponseMessage response, StreamReader reader) : IAsyncDisposable {
        /// <summary>The lines of the next event.</summary>
        public async Task<string[]> NextAsync() {
            List<string> lines = [];
            while (await reader.ReadLineAsync(Ct) is { Length: > 0 } line) lines.Add(line);
            return [.. lines];
        }

        public ValueTask DisposeAsync() {
            reader.Dispose();
            response.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
