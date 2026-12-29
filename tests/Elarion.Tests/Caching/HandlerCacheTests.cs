using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Pipeline;
using Elarion.Caching;
using Elarion.Tests.Coordination;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Caching;

/// <summary>
/// The cache of a node on its own (ADR-0301): computations that overlap an eviction, callers that wait together, what it does while the
/// node hears nothing, and its limits. The handlers are the test's, which holds them where it wants.
/// </summary>
public sealed class HandlerCacheTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // SC-002, on the node of the command.
    [Fact]
    public async Task Spec0150_FR004_AResultWhoseComputationOverlapsTheEviction_IsNotKept_AndIsForThoseWhoAskedBefore() {
        await using var node = new CacheNode();
        var state = "old";
        var held = new HeldHandler(() => state);
        var before = node.GetAsync(1, held.RunAsync);
        await held.HasReadAsync();
        var waiting = node.GetAsync(1, held.RunAsync);

        state = "new";
        await node.EvictAsync("notes");
        var after = await node.GetAsync(1, _ => ValueTask.FromResult(state)).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        held.Release();

        after.Should().Be("new", "a caller who asks after the eviction does not wait for the old computation");
        (await before).Should().Be("old");
        (await waiting).Should().Be("old");
        (await node.GetAsync(1, NotCalled)).Should().Be("new", "the old computation ended last, and its result is not kept");
    }

    [Fact]
    public async Task Spec0150_FR007_WhenTheHandlerThrows_EverybodyWhoWaitsGetsThatFailure_AndItRanOnce() {
        await using var node = new CacheNode();
        var held = new HeldHandler(() => throw new InvalidOperationException("broken"));
        var callers = Enumerable.Range(0, 20).Select(_ => node.GetAsync(1, held.RunAsync)).ToList();
        await held.IsCalledAsync();

        held.Release();

        foreach (var caller in callers)
            (await FluentActions.Awaiting(() => caller).Should().ThrowAsync<InvalidOperationException>()).WithMessage("broken");
        held.Calls.Should().Be(1);
        (await node.GetAsync(1, static _ => ValueTask.FromResult("again"))).Should().Be("again");
    }

    [Fact]
    public async Task Spec0150_FR007_AFailedResult_IsSharedByThoseWhoWait_AndNotKept() {
        await using var node = new CacheNode();
        var policy = new TestResultCachePolicy<int, string>("result", HandlerCacheScope.Global, "notes");
        var held = new HeldHandler(static () => "unused");
        var callers = Enumerable.Range(0, 5).Select(_ => node.GetAsync(policy, 1, async ct => {
            await held.RunAsync(ct);
            return Result<string>.Failure(AppError.NotFound("missing"));
        })).ToList();
        await held.IsCalledAsync();
        held.Release();

        foreach (var caller in callers) (await caller).Error.Message.Should().Be("missing");
        held.Calls.Should().Be(1);
        node.Store.Count.Should().Be(0);
    }

    [Fact]
    public async Task Spec0150_FR007_WhenTheCallerThatComputesGoesAway_TheOthersAreStillAnswered() {
        await using var node = new CacheNode();
        using var gone = new CancellationTokenSource();
        var held = new HeldHandler(static () => "never");
        var first = node.GetAsync(1, held.RunAsync, gone.Token);
        await held.IsCalledAsync();
        var calls = 0;
        var others = Enumerable.Range(0, 19).Select(_ => node.GetAsync(1, _ => {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult("answer");
        })).ToList();

        await gone.CancelAsync();

        await FluentActions.Awaiting(() => first).Should().ThrowAsync<OperationCanceledException>();
        (await Task.WhenAll(others)).Should().AllBe("answer");
        calls.Should().Be(1);
    }

    [Fact]
    public async Task ACallerThatWaitsAndGoesAway_EndsNobodyElsesCall() {
        await using var node = new CacheNode();
        using var gone = new CancellationTokenSource();
        var held = new HeldHandler(static () => "answer");
        var first = node.GetAsync(1, held.RunAsync);
        await held.IsCalledAsync();
        var waiting = node.GetAsync(1, NotCalled, gone.Token);

        await gone.CancelAsync();
        await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
        held.Release();

        (await first).Should().Be("answer");
        (await node.GetAsync(1, NotCalled)).Should().Be("answer");
    }

    [Fact]
    public async Task Spec0150_FR012_ANodeThatDoesNotHear_RunsTheHandler_AndAnswersNothingItCachedBefore() {
        var channel = new OutsideChannel();
        var hints = channel.AddNode();
        await using var node = new CacheNode(services => services.AddSingleton<INodeHints>(hints));
        (await node.GetAsync(1, static _ => ValueTask.FromResult("before"))).Should().Be("before");
        (await node.GetAsync(1, NotCalled)).Should().Be("before");

        hints.IsInterrupted = true;
        (await node.GetAsync(1, static _ => ValueTask.FromResult("current 1"))).Should().Be("current 1");
        (await node.GetAsync(1, static _ => ValueTask.FromResult("current 2"))).Should().Be("current 2", "nothing is kept meanwhile");
        hints.IsInterrupted = false;

        (await node.GetAsync(1, static _ => ValueTask.FromResult("after"))).Should().Be("after");
        (await node.GetAsync(1, NotCalled)).Should().Be("after");
    }

    // A node that is just starting: what it computes before it hears the others may be old already.
    [Fact]
    public async Task Spec0150_FR012_BeforeTheNodeHears_NothingIsKept_AndAComputationThatBeganBeforeAnInterruptionIsNotEither() {
        var channel = new OutsideChannel();
        var hints = channel.AddNode();
        hints.IsInterrupted = true;
        await using var node = new CacheNode(services => services.AddSingleton<INodeHints>(hints));
        await node.GetAsync(1, static _ => ValueTask.FromResult("too early"));
        hints.IsInterrupted = false;

        var held = new HeldHandler(static () => "old");
        var caller = node.GetAsync(1, held.RunAsync);
        await held.HasReadAsync();
        hints.IsInterrupted = true;
        hints.IsInterrupted = false;
        held.Release();

        (await caller).Should().Be("old");
        (await node.GetAsync(1, static _ => ValueTask.FromResult("new"))).Should().Be("new");
    }

    [Fact]
    public async Task Spec0150_FR009_ARequestForACurrentAnswer_WaitsForACommitThatIsUnderWay() {
        await using var node = new CacheNode();
        await node.GetAsync(1, static _ => ValueTask.FromResult("old"));
        var commit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tags = HandlerCacheEviction.Write(["global:tag:notes"]).Single();
        _ = node.Services.GetRequiredService<INodeHints>().SendAsync(HandlerCacheEviction.Channel, tags, commit.Task);

        var current = node.GetCurrentAsync(1, static _ => ValueTask.FromResult("new"));
        (await node.GetAsync(1, NotCalled)).Should().Be("old");
        current.IsCompleted.Should().BeFalse();
        commit.SetResult(true);

        (await current).Should().Be("new");
    }

    [Fact]
    public async Task Spec0150_FR009_WhenTheNodeCannotFindOut_TheHandlerRuns_AndTheKeptResultStays() {
        await using var node = new CacheNode();
        await node.GetAsync(1, static _ => ValueTask.FromResult("old"));
        var never = new TaskCompletionSource<bool>();
        _ = node.Services.GetRequiredService<INodeHints>().SendAsync(HandlerCacheEviction.Channel, "{}", never.Task);

        (await node.GetCurrentAsync(1, static _ => ValueTask.FromResult("new"))).Should().Be("new");

        (await node.GetAsync(1, NotCalled)).Should().Be("old");
        never.SetResult(false);
    }

    [Fact]
    public async Task ANodeThatCachesNothing_DoesNotListen_AndStillEvictsForTheOthers() {
        var channel = new OutsideChannel();
        await using var reader = new CacheNode(services => services.AddSingleton<INodeHints>(_ => channel.AddNode()));
        await using var worker = new CacheNode(services => services.AddSingleton<INodeHints>(_ => channel.AddNode()));
        await reader.GetAsync(1, static _ => ValueTask.FromResult("old"));

        await worker.EvictAsync("notes");

        worker.Store.IsHearing.Should().BeFalse("only a cached query makes a node listen");
        await Wait.UntilAsync(() => reader.Store.Count == 0);
    }

    [Theory]
    [InlineData("""{"tags":["notes"]}""")]
    [InlineData("""["notes",3]""")]
    [InlineData("notes")]
    public async Task Spec0150_FR030_AnEvictionTheNodeCannotRead_DropsEverything(string text) {
        await using var node = new CacheNode();
        await node.GetAsync(1, static _ => ValueTask.FromResult("a"));
        await node.GetAsync(2, static _ => ValueTask.FromResult("b"));

        await node.Services.GetRequiredService<INodeHints>().SendAsync("elarion_cache", text);

        node.Store.Count.Should().Be(0);
    }

    [Fact]
    public async Task ManyTags_AreEvictedWithSeveralTexts_AndOnlyTheirResultsGo() {
        await using var node = new CacheNode();
        var tags = Enumerable.Range(0, 500).Select(static i => $"resource-{i}-with-ä-\"name\"").ToArray();
        await node.GetAsync(new TestCachePolicy<int, string>("many", HandlerCacheScope.Global, tags[499]), 1, static _ => ValueTask.FromResult("a"));
        await node.GetAsync(1, static _ => ValueTask.FromResult("stays"));

        await node.EvictAsync(tags);

        node.Store.Count.Should().Be(1);
        (await node.GetAsync(1, NotCalled)).Should().Be("stays");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Spec0150_FR006_InAUnitOfWork_AndWithUnsavedChanges_TheHandlerRuns_AndNothingIsKept(bool isOpen, bool hasPendingChanges) {
        var work = new ScopesWork();
        await using var node = new CacheNode(services => services.AddSingleton<IUnitOfWork>(work));
        await node.GetAsync(1, static _ => ValueTask.FromResult("kept"));

        (work.IsOpen, work.HasPendingChanges) = (isOpen, hasPendingChanges);
        (await node.GetAsync(1, static _ => ValueTask.FromResult("own change"))).Should().Be("own change");
        (await node.GetAsync(2, static _ => ValueTask.FromResult("own change"))).Should().Be("own change");
        (work.IsOpen, work.HasPendingChanges) = (false, false);

        (await node.GetAsync(1, NotCalled)).Should().Be("kept");
        (await node.GetAsync(2, static _ => ValueTask.FromResult("from the start"))).Should().Be("from the start");
    }

    [Fact]
    public async Task Spec0150_FR006_InATransactionScope_TheHandlerRuns_AndNothingIsKept() {
        await using var node = new CacheNode();
        using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            await node.GetAsync(1, static _ => ValueTask.FromResult("own change"));

        node.Store.Count.Should().Be(0);
    }

    [Fact]
    public async Task Spec0150_FR027_TheMemoryStaysWithinTheLimit_AndWhatWasUsedLastStays() {
        await using var node = new CacheNode(configuration: ("Elarion:Caching:MemoryLimitMegabytes", "1"));
        var value = new string('x', 100_000);
        for (var i = 0; i < 20; i++) {
            await node.GetAsync(i, _ => ValueTask.FromResult(value));
            // The first one is asked for all the time.
            await node.GetAsync(0, NotCalled);
        }

        node.Store.Bytes.Should().BeInRange(900_000, 1024 * 1024);
        (await node.GetAsync(0, NotCalled)).Should().Be(value);
        (await node.GetAsync(19, NotCalled)).Should().Be(value);
        (await node.GetAsync(1, static _ => ValueTask.FromResult("again"))).Should().Be("again");
    }

    [Fact]
    public async Task Spec0150_FR027_AResultAboveOneMegabyte_IsAnswered_AndNotKept() {
        await using var node = new CacheNode();
        var value = new string('x', 1024 * 1024);

        (await node.GetAsync(1, _ => ValueTask.FromResult(value))).Should().Be(value);

        (node.Store.Count, node.Store.Bytes).Should().Be((0, 0L));
        (await node.GetAsync(1, static _ => ValueTask.FromResult("again"))).Should().Be("again");
    }

    [Fact]
    public async Task WithoutMemory_NothingIsKept_AndCallersStillShareOneComputation() {
        await using var node = new CacheNode(configuration: ("Elarion:Caching:MemoryLimitMegabytes", "0"));
        var held = new HeldHandler(static () => "answer");
        var callers = Enumerable.Range(0, 10).Select(_ => node.GetAsync(1, held.RunAsync)).ToList();
        await held.IsCalledAsync();
        held.Release();

        (await Task.WhenAll(callers)).Should().AllBe("answer");
        held.Calls.Should().Be(1);
        node.Store.Count.Should().Be(0);
    }

    [Theory]
    [InlineData("many")]
    [InlineData("-1")]
    public async Task AMemoryLimitThatIsNone_IsRefused_NamingTheKey(string value) {
        await using var node = new CacheNode(configuration: ("Elarion:Caching:MemoryLimitMegabytes", value));

        var act = () => node.Store;

        act.Should().Throw<InvalidOperationException>().WithMessage($"*Elarion:Caching:MemoryLimitMegabytes*{value}*");
    }

    [Fact]
    public async Task AResult_IsAnsweredForItsDuration_CountedFromTheStartOfItsHandler_AndThenLeavesTheMemory() {
        var clock = new FakeTimeProvider();
        await using var node = new CacheNode(services => services.AddSingleton<TimeProvider>(clock));
        await node.GetAsync(1, _ => {
            clock.Advance(TimeSpan.FromSeconds(20));
            return ValueTask.FromResult("a");
        });

        clock.Advance(TimeSpan.FromSeconds(39));
        (await node.GetAsync(1, NotCalled)).Should().Be("a");
        clock.Advance(TimeSpan.FromSeconds(1));
        (await node.GetAsync(1, static _ => ValueTask.FromResult("b"))).Should().Be("b");

        // Nobody asks for it again, and another result that is stored a minute later takes it out.
        clock.Advance(TimeSpan.FromSeconds(61));
        await node.GetAsync(2, static _ => ValueTask.FromResult("c"));
        node.Store.Count.Should().Be(1);
    }

    // FR-026.
    [Fact]
    public async Task ADefaultEviction_IsSentAfterTheCommit_WhenNoQueryIsCachedUnderIt_AndByOneNodeNotAtAll() {
        var channel = new OutsideChannel();
        var hints = channel.AddNode();
        await using var several = new CacheNode(services => services.AddSingleton<INodeHints>(hints).AddSingleton(new HandlerCacheTags("notes")));
        await using var one = new CacheNode(static services => services.AddSingleton(new HandlerCacheTags("notes")));
        var log = new Evictions();
        await using var listening = one.Services.GetRequiredService<INodeHints>().Listen("elarion_cache", log);

        await several.EvictAsync(new TestEviction(HandlerCacheScope.Global, "unread") { IsDefault = true });
        await one.EvictAsync(new TestEviction(HandlerCacheScope.Global, "unread") { IsDefault = true });
        await one.EvictAsync(new TestEviction(HandlerCacheScope.Global, "notes") { IsDefault = true });
        await one.EvictAsync(new TestEviction(HandlerCacheScope.Global, "unread"));

        hints.Sent.Should().Be(1);
        log.Heard.Should().Equal("""["global:tag:notes"]""", """["global:tag:unread"]""");
    }

    // A policy the host did not register, such as one an application wrote itself.
    [Fact]
    public async Task ATagThatAQueryUsed_CountsAsCachedFromThenOn() {
        await using var node = new CacheNode(static services => services.AddSingleton(new HandlerCacheTags("other")));
        await node.GetAsync(1, static _ => ValueTask.FromResult("old"));

        await node.EvictAsync(new TestEviction(HandlerCacheScope.Global, "notes") { IsDefault = true });

        (await node.GetAsync(1, static _ => ValueTask.FromResult("new"))).Should().Be("new");
    }

    // Many threads that query and evict: whoever asks after an eviction has ended never gets what was there before it.
    [Fact]
    public async Task Spec0150_SC002_UnderLoad_NobodyGetsAStateOlderThanTheLastEvictionBeforeTheQuestion() {
        await using var node = new CacheNode();
        long state = 0, evicted = 0;
        var answered = 0;
        using var end = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var policy = new TestCachePolicy<int, long>("load", HandlerCacheScope.Global, "notes");
        var readers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () => {
            var reads = 0;
            while (!end.IsCancellationRequested) {
                var before = Volatile.Read(ref evicted);
                var seen = await node.GetAsync(policy, 1, async _ => {
                    var read = Volatile.Read(ref state);
                    await Task.Yield();
                    return read;
                });
                seen.Should().BeGreaterThanOrEqualTo(before);
                if (reads++ == 0)
                    Interlocked.Increment(ref answered);
            }

            return reads;
        }, Ct)).ToList();

        // A busy machine may give a reader its first turn after a thousand evictions, so they go on until each reader had an answer. One
        // that ended early has failed, and says so below.
        var round = 0;
        while (round < 1000 || (Volatile.Read(ref answered) < readers.Count && !readers.Exists(static reader => reader.IsCompleted))) {
            round++;
            Volatile.Write(ref state, round);
            await node.EvictAsync("notes");
            Volatile.Write(ref evicted, round);
            await Task.Yield();
        }

        await end.CancelAsync();
        (await Task.WhenAll(readers)).Should().OnlyContain(static reads => reads > 0);
        (await node.GetAsync(policy, 1, _ => ValueTask.FromResult(Volatile.Read(ref state)))).Should().Be(round);
    }

    private static ValueTask<string> NotCalled(CancellationToken ct) {
        throw new InvalidOperationException("The result should have come from the cache.");
    }

    /// <summary>A node with nothing but the cache; each call has a scope of its own, as a request does.</summary>
    private sealed class CacheNode : IAsyncDisposable {
        private static readonly TestCachePolicy<int, string> Notes = new("notes", HandlerCacheScope.Global, "notes");
        private readonly ServiceProvider _services;

        public CacheNode(Action<IServiceCollection>? configure = null, (string Key, string Value)? configuration = null) {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
                configuration is { } setting ? [new(setting.Key, setting.Value)] : []).Build());
            configure?.Invoke(services);
            services.AddElarionHandlerCaching();
            _services = services.BuildServiceProvider();
        }

        public IServiceProvider Services => _services;

        public HandlerCacheStore Store => _services.GetRequiredService<HandlerCacheStore>();

        public Task<string> GetAsync(int id, Func<CancellationToken, ValueTask<string>> handler, CancellationToken? ct = null) {
            return GetAsync(Notes, id, handler, ct);
        }

        /// <summary>As a request that asks for a current answer does.</summary>
        public Task<string> GetCurrentAsync(int id, Func<CancellationToken, ValueTask<string>> handler) {
            var asked = new DispatchScopeContext();
            asked.Set(CacheFreshness.Current);
            return GetAsync(Notes, id, handler, asked: asked);
        }

        public async Task<T> GetAsync<T>(IHandlerCachePolicy<int, T> policy, int id, Func<CancellationToken, ValueTask<T>> handler,
            CancellationToken? ct = null, DispatchScopeContext? asked = null) {
            await using var scope = _services.CreateDispatchScope(asked);
            return await scope.ServiceProvider.GetRequiredService<IHandlerCache>().GetOrCreateAsync(policy, id, handler, ct ?? Ct);
        }

        public Task EvictAsync(params string[] tags) {
            return EvictAsync(new TestEviction(HandlerCacheScope.Global, tags));
        }

        public async Task EvictAsync(IHandlerCacheInvalidationPolicy policy) {
            await using var scope = _services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IHandlerCache>().InvalidateWithCommitAsync(policy, Ct);
        }

        public ValueTask DisposeAsync() {
            return _services.DisposeAsync();
        }
    }

    /// <summary>A handler that reads and then waits until the test lets it answer.</summary>
    private sealed class HeldHandler(Func<string> read) {
        private readonly TaskCompletionSource _called = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public async ValueTask<string> RunAsync(CancellationToken ct) {
            Interlocked.Increment(ref _calls);
            _called.TrySetResult();
            string? value = null;
            Exception? failure = null;
            try {
                value = read();
            }
            catch (InvalidOperationException thrown) {
                failure = thrown;
            }

            _read.TrySetResult();
            await _released.Task.WaitAsync(ct);
            return failure is null ? value! : throw failure;
        }

        public Task IsCalledAsync() {
            return _called.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }

        public Task HasReadAsync() {
            return _read.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }

        public void Release() {
            _released.TrySetResult();
        }
    }

    private sealed class ScopesWork : IUnitOfWork {
        public bool IsOpen { get; set; }

        public bool HasPendingChanges { get; set; }

        public ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) {
            throw new NotSupportedException();
        }
    }

    private sealed class Evictions : INodeHintListener {
        private readonly ConcurrentQueue<string> _heard = new();

        public IReadOnlyList<string> Heard => [.. _heard];

        public void Received(string text) {
            _heard.Enqueue(text);
        }

        public void Listening() {
        }
    }
}
