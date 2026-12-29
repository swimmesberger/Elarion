using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Tests.Jobs;
using Xunit;

namespace Elarion.Tests.Coordination;

/// <summary>Remembers what a node heard, in its order.</summary>
internal sealed class HintLog(string name = "") : INodeHintListener {
    private readonly ConcurrentQueue<string> _heard = new();
    private int _listenings;
    private int _interruptions;

    public IReadOnlyList<string> Heard => [.. _heard];

    public int Listenings => Volatile.Read(ref _listenings);

    public int Interruptions => Volatile.Read(ref _interruptions);

    public void Received(string text) {
        _heard.Enqueue(name + text);
    }

    public void Listening() {
        Interlocked.Increment(ref _listenings);
    }

    public void Interrupted() {
        Interlocked.Increment(ref _interruptions);
    }

    /// <summary>The same log for another channel, whose texts get <paramref name="prefix"/>.</summary>
    public INodeHintListener For(string prefix) {
        return new Named(this, prefix);
    }

    private sealed class Named(HintLog log, string prefix) : INodeHintListener {
        public void Received(string text) {
            log.Received(prefix + text);
        }

        public void Listening() {
            log.Listening();
        }

        public void Interrupted() {
            log.Interrupted();
        }
    }
}

/// <summary>
/// What every <see cref="INodeHints"/> does (ADR-0300), whoever carries the texts: the one in the process, the one on PostgreSQL and
/// one an application brings.
/// </summary>
public abstract class NodeHintsContractTests {
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The node that sends and one that hears; the same one on a host of one node.</summary>
    private protected abstract Task<(INodeHints Sender, INodeHints Hearer)> NodesAsync();

    [Fact]
    public async Task ANodeHears_InTheOrderOfTheSends_WhateverTheChannel() {
        var (sender, hearer) = await NodesAsync();
        var log = new HintLog();
        await using var _ = hearer.Listen("one", log.For("1:"));
        await using var __ = hearer.Listen("two", log.For("2:"));
        await HeardAsync(log, 2);

        var expected = new List<string>();
        for (var i = 0; i < 300; i++) {
            sender.Send(i % 3 == 0 ? "two" : "one", i.ToString());
            expected.Add((i % 3 == 0 ? "2:" : "1:") + i);
        }

        await Wait.UntilAsync(() => log.Heard.Count == 300, describe: () => $"{log.Heard.Count} of 300");
        log.Heard.Should().Equal(expected);
    }

    [Fact]
    public async Task WhatWasSentAndAwaited_IsHeardAfterCatchingUp() {
        var (sender, hearer) = await NodesAsync();
        var log = new HintLog();
        await using var _ = hearer.Listen("one", log);
        await HeardAsync(log, 1);

        for (var i = 1; i <= 50; i++) {
            await sender.SendAsync("one", i.ToString());
            (await hearer.CatchUpAsync(Ct)).Should().BeTrue();
            log.Heard.Should().HaveCount(i);
        }
    }

    [Fact]
    public async Task AHintWithACommit_GoesOnceItCommitted_AndNeverWhenItDidNot() {
        var (sender, hearer) = await NodesAsync();
        var log = new HintLog();
        await using var _ = hearer.Listen("one", log);
        await HeardAsync(log, 1);
        var (committed, refused) = (new TaskCompletionSource<bool>(), new TaskCompletionSource<bool>());

        var first = sender.SendAsync("one", "refused", refused.Task);
        var second = sender.SendAsync("one", "committed", committed.Task);
        sender.Send("one", "before");
        await Wait.UntilAsync(() => log.Heard.Count == 1);
        first.IsCompleted.Should().BeFalse();
        refused.SetResult(false);
        committed.SetResult(true);
        await Task.WhenAll(first, second);
        (await hearer.CatchUpAsync(Ct)).Should().BeTrue();

        log.Heard.Should().Equal("before", "committed");
    }

    // FR-034: a request that arrives between the COMMIT and its hint.
    [Fact]
    public async Task CatchingUp_WaitsForTheCommitsOfItsNodeThatAreUnderWay() {
        var (sender, _) = await NodesAsync();
        var log = new HintLog();
        await using var __ = sender.Listen("one", log);
        await HeardAsync(log, 1);
        var commit = new TaskCompletionSource<bool>();
        var sending = sender.SendAsync("one", "changed", commit.Task);

        var catchingUp = sender.CatchUpAsync(Ct).AsTask();
        await Task.Delay(50, Ct);
        catchingUp.IsCompleted.Should().BeFalse();
        commit.SetResult(true);

        (await catchingUp).Should().BeTrue();
        log.Heard.Should().Equal("changed");
        await sending;
    }

    // FR-016.
    [Fact]
    public async Task AListenerThatIsAddedWhileOthersHear_LosesThemNothing() {
        var (sender, hearer) = await NodesAsync();
        var log = new HintLog();
        await using var _ = hearer.Listen("one", log);
        await HeardAsync(log, 1);
        var added = new List<(HintLog Log, IAsyncDisposable Handle)>();

        var sending = Task.Run(async () => {
            for (var i = 0; i < 200; i++) await sender.SendAsync("one", i.ToString());
        }, Ct);
        for (var i = 0; i < 10; i++) {
            var other = new HintLog();
            added.Add((other, hearer.Listen("added" + i, other)));
            await Task.Delay(3, Ct);
        }

        await sending;
        foreach (var (other, _) in added) await HeardAsync(other, 1);
        (await hearer.CatchUpAsync(Ct)).Should().BeTrue();
        log.Heard.Should().Equal(Enumerable.Range(0, 200).Select(static i => i.ToString()));
        // Only the new one looks at everything: the others heard all the time.
        log.Listenings.Should().Be(1);
        log.Interruptions.Should().Be(0);
        foreach (var (_, handle) in added) await handle.DisposeAsync();
    }

    [Fact]
    public async Task AListenerThatFails_KeepsTheTextFromNobodyElse_AndOneThatLeft_HearsNothing() {
        var (sender, hearer) = await NodesAsync();
        var (log, gone) = (new HintLog(), new HintLog());
        await using var failing = hearer.Listen("one", new Failing());
        var left = hearer.Listen("one", gone);
        await using var _ = hearer.Listen("one", log);
        await HeardAsync(log, 1);
        await left.DisposeAsync();

        await sender.SendAsync("one", "a");
        await sender.SendAsync("one", "b");
        await Wait.UntilAsync(() => log.Heard.Count == 2);

        log.Heard.Should().Equal("a", "b");
        gone.Heard.Should().BeEmpty();
    }

    // FR-015: refused when it is handed over, so that it holds up no other.
    [Theory]
    [InlineData("one", "")]
    [InlineData("one", "a\0b")]
    [InlineData("", "text")]
    public async Task ATextNoChannelCanCarry_IsRefusedAtOnce(string channel, string text) {
        var (sender, _) = await NodesAsync();

        FluentActions.Invoking(() => sender.Send(channel, text)).Should().Throw<ArgumentException>();
        await FluentActions.Awaiting(() => sender.SendAsync(channel, text)).Should().ThrowAsync<ArgumentException>();
        // Not an attribute's value: that is stored as UTF-8, which has no such text either.
        FluentActions.Invoking(() => sender.Send("one", "half of " + '\ud83d' + " a pair")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => sender.Send("one", new string('é', 4000))).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => sender.Send(new string('c', 64), "text")).Should().Throw<ArgumentException>();
        sender.Send("one", new string('a', 7999));
    }

    private protected static Task HeardAsync(HintLog log, int listenings) {
        return Wait.UntilAsync(() => log.Listenings >= listenings, describe: () => "the node does not listen");
    }

    private sealed class Failing : INodeHintListener {
        public void Received(string text) {
            throw new InvalidOperationException("The listener fails.");
        }

        public void Listening() {
        }
    }
}
