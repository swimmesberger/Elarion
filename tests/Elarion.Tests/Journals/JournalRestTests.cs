using System.Data.Common;
using System.Transactions;
using Elarion.Abstractions;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Pipeline;
using Elarion.Journals;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Journals;

/// <summary>
/// The journals of a host that is one node rest (ADR-0322): the worker and the feeds ask the database when they are told, and no
/// entry is lost by that. The longest rest is ten minutes here, so an entry that arrives was not found by chance.
/// </summary>
[Trait("Category", "Integration")]
public sealed class JournalRestTests(JournalFixture fixture) : IClassFixture<JournalFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void OneNode(IServiceCollection services) {
        services.AddElarionNodeHints(static options => options.SeveralNodes = false);
    }

    private async Task<JournalNode> RestingAsync(TimeSpan? lease = null, Action<IServiceCollection>? services = null) {
        var node = await fixture.StartAsync(start: false, services: collection => {
            OneNode(collection);
            services?.Invoke(collection);
        });
        node.Options.LeaseDuration = lease ?? node.Options.LeaseDuration;
        node.Options.LongestRest = TimeSpan.FromMinutes(10);
        await node.StartAsync();
        await RestsAsync(node);
        return node;
    }

    // It rests, and has nothing left to look for.
    private static async Task RestsAsync(JournalNode node) {
        await node.WaitAsync(async () => {
            if (!node.Worker.Rests) return false;

            var polls = node.Worker.Polls;
            await TurnsAsync(node, 3);
            return node.Worker.Rests && node.Worker.Polls == polls;
        });
    }

    private static async Task TurnsAsync(JournalNode node, int count) {
        var turns = node.Worker.Turns;
        await node.WaitAsync(() => Task.FromResult(node.Worker.Turns >= turns + count));
    }

    private static Task GotAsync(JournalNode node, string key, int count) {
        return node.WaitAsync(() => Task.FromResult(node.Got("order-paid", key).Count >= count));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIdleWorker_AsksOnceATurnWithSeveralNodes_AndNothingOnTheOnlyOne(bool severalNodes) {
        await using var node = severalNodes ? await fixture.StartAsync() : await RestingAsync();
        await node.AppendAsync(JournalNode.Paid("before", 3));
        await node.DoneAsync("order-state", "order-paid");
        if (!severalNodes) await RestsAsync(node);

        var log = new LookLog(node.Host.Services.GetRequiredService<ISqlOwnStoreDatabase>().GetDataSource().ConnectionString);
        var turns = node.Worker.Turns;
        using (SqlCommandListeners.Add(log)) await TurnsAsync(node, 40);

        turns = node.Worker.Turns - turns;
        if (severalNodes) Assert.InRange(log.Looks, turns - 2, turns + 2);
        else Assert.Equal(0, log.Looks);
    }

    // The renewal of the lease and the assignment go by the clock and not by the turns.
    private sealed class LookLog(string connectionString) : ISqlCommandListener {
        private int _looks;

        public int Looks => Volatile.Read(ref _looks);

        public void OnCommand(DbCommand command) {
            if (command.Connection?.ConnectionString == connectionString && command.CommandText.Contains("AS stopped", StringComparison.Ordinal))
                Interlocked.Increment(ref _looks);
        }
    }

    [Fact]
    public async Task AnEntryOfTheSameProcess_ArrivesWithoutWaitingForATurn() {
        await using var node = await RestingAsync();
        // Its next turn would be in ten minutes, so only the signal of the commit can start it.
        // It is told once: a worker that is in a turn while the interval changes would take its next one in ten minutes.
        var turns = node.Worker.Turns;
        node.Options.PollingInterval = TimeSpan.FromMinutes(10);
        node.Host.Services.GetRequiredService<JournalWakeUp>().Signal("");
        await node.WaitAsync(() => Task.FromResult(node.Worker.Turns > turns));

        for (var number = 1; number <= 3; number++) {
            await node.AppendAsync(new OrderPaid("now", number));
            await GotAsync(node, "now", number);
        }

        Assert.Equal([1, 2, 3], node.Got("order-paid", "now"));
    }

    [Fact]
    public async Task AnEntryThatFailed_IsTriedAgain_AndTheOnesBehindItFollow() {
        await using var node = await RestingAsync();
        var failures = 0;
        node.Script.Behavior = call => Task.FromResult(call is { Consumer: "order-paid", Numbers: [1] } && Interlocked.Increment(ref failures) < 3
            ? Result.Failure(AppError.Internal("Not yet."))
            : Result.Success());
        await node.AppendAsync(JournalNode.Paid("again", 2));

        await GotAsync(node, "again", 4);
        Assert.Equal([1, 1, 1, 2], node.Got("order-paid", "again"));
        await node.DoneAsync("order-paid");
    }

    [Fact]
    public async Task Spec0161_FR018_AnEntryThisBuildCannotRead_IsReadAgainWhenItsTimeComes_AndTheOnesBehindItFollow() {
        var unread = 2;
        await using var node = await RestingAsync(services: collection => TwoBuilds.CannotRead<OrderPaid>(collection,
            paid => paid.Number == 1 && Interlocked.Decrement(ref unread) >= 0));
        await node.AppendAsync(JournalNode.Paid("unread", 2));

        await GotAsync(node, "unread", 2);
        Assert.Equal([1, 2], node.Got("order-paid", "unread"));
        await node.DoneAsync("order-paid");
    }

    [Fact]
    public async Task APausedConsumer_GoesOnWhenItIsResumed() {
        await using var node = await RestingAsync();
        await node.ControlAsync(static control => control.PauseAsync("order-paid", ct: Ct));
        await node.AppendAsync(new OrderPaid("paused", 1));
        await RestsAsync(node);
        Assert.Empty(node.Got("order-paid", "paused"));

        await node.ControlAsync(static control => control.ResumeAsync("order-paid", Ct));
        await GotAsync(node, "paused", 1);
    }

    [Fact]
    public async Task AnEntryNobodyToldOf_IsFoundAfterTheLongestRest() {
        await using var node = await RestingAsync();
        // Another process without a worker, which nobody configured for: nothing of it is registered, and nothing here is told.
        await using (var other = await fixture.JoinAsync(node, false, OneNode)) await other.AppendAsync(new OrderPaid("untold", 1));
        await TurnsAsync(node, 5);
        Assert.Empty(node.Got("order-paid", "untold"));

        node.Options.LongestRest = TimeSpan.FromMilliseconds(500);
        await GotAsync(node, "untold", 1);
    }

    // It renews less often while it rests, and must not judge the lease it has by a setting that changed since.
    [Fact]
    public async Task ALeaseThatIsMadeLonger_IsRenewedBeforeTheOldOneEnds() {
        await using var node = await RestingAsync(TimeSpan.FromSeconds(2));
        node.Options.LeaseDuration = TimeSpan.FromMinutes(10);
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);

        await node.AppendAsync(new OrderPaid("longer", 1));
        await GotAsync(node, "longer", 1);
    }

    [Fact]
    public async Task ACommitThatFails_MakesTheWorkerLook_BecauseItMayHaveReachedTheDatabase() {
        await using var node = await RestingAsync();
        await using (var scope = node.Host.CreateScope())
            await scope.Session.ExecuteAsync(SqlStatement.Verbatim("CREATE TABLE late_checks (id int UNIQUE DEFERRABLE INITIALLY DEFERRED)"), Ct);
        var polls = node.Worker.Polls;
        await using (var scope = node.Host.CreateScope()) {
            await using var unit = await scope.Get<IUnitOfWork>().BeginAsync(new UnitOfWorkOptions(), Ct);
            await scope.Get<IJournal<OrderEntry>>().AppendAsync(new OrderPaid("unknown", 1), Ct);
            await scope.Session.ExecuteAsync($"INSERT INTO late_checks VALUES (1), (1)", Ct);
            await Assert.ThrowsAnyAsync<Exception>(async () => await unit.CommitAsync(Ct));
        }

        await node.WaitAsync(() => Task.FromResult(node.Worker.Polls > polls));
        Assert.Empty(node.Script.Calls);
    }

    [Fact]
    public async Task AnEntryOfATransactionScope_ArrivesWhenThatCompletes() {
        await using var node = await RestingAsync();
        using (var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled)) {
            await node.AppendAsync(new OrderPaid("ambient", 1));
            // The worker was told at once and found nothing.
            await TurnsAsync(node, 5);
            Assert.Empty(node.Got("order-paid", "ambient"));
            ambient.Complete();
        }

        await GotAsync(node, "ambient", 1);
    }

    [Fact]
    public async Task ACrashWithAnEntryRunning_LosesNothing_AndTheNextProcessRestsOnceItIsAlone() {
        await using var node = await RestingAsync();
        node.Options.LeaseDuration = TimeSpan.FromSeconds(4);
        node.Script.Behavior = static async call => {
            await Task.Delay(Timeout.Infinite, call.Token);
            return Result.Success();
        };
        await node.AppendAsync(new OrderPaid("crash", 1));
        await GotAsync(node, "crash", 1);
        node.Worker.Crash();

        await using var next = await fixture.JoinAsync(node, false, OneNode);
        next.Options.LongestRest = TimeSpan.FromMinutes(10);
        next.Options.LeaseDuration = TimeSpan.FromSeconds(4);
        await next.StartAsync();
        await TurnsAsync(next, 3);
        Assert.False(next.Worker.Rests);

        await GotAsync(next, "crash", 1);
        await RestsAsync(next);
    }

    [Fact]
    public async Task TwoProcessesThatOverlap_ShareTheSlices_AndTheOneThatStaysTakesThemAll() {
        await using var old = await RestingAsync();
        await using var next = await fixture.JoinAsync(old, false, OneNode);
        next.Options.LongestRest = TimeSpan.FromMinutes(10);
        await next.StartAsync();
        await old.WaitAsync(() => Task.FromResult(old.Worker.SliceCount > 0 && old.Worker.SliceCount == next.Worker.SliceCount));
        Assert.False(old.Worker.Rests || next.Worker.Rests);

        // Written by either, read by both.
        for (var number = 1; number <= 10; number++) {
            await old.AppendAsync(new OrderPaid($"old-{number}", number));
            await next.AppendAsync(new OrderPaid($"new-{number}", number));
        }

        await old.WaitAsync(() => Task.FromResult(old.Got("order-paid").Count + next.Got("order-paid").Count == 20));
        var slices = old.Worker.SliceCount * 2;
        await next.StopAsync();
        // It takes what the other one had as soon as it rests, and not with its next assignment a minute later.
        await old.WaitAsync(() => Task.FromResult(old.Worker.Rests));
        await TurnsAsync(old, 10);
        Assert.Equal(slices, old.Worker.SliceCount);
    }

    [Fact]
    public async Task AStream_IsToldOfTheEntriesOfItsProcess_AndFindsThoseOfAnother() {
        await using var node = await RestingAsync();
        await using var stream = await JournalStream.OpenAsync(node, new JournalReadOptions { Key = "a" });
        await stream.UntilAsync(static items => items.Count == 1);
        for (var number = 1; number <= 3; number++) {
            await node.AppendAsync(new OrderPaid("a", number));
            await stream.UntilAsync(_ => stream.Values.Count == number);
        }

        node.Options.LongestRest = TimeSpan.FromMilliseconds(500);
        await using (var other = await fixture.JoinAsync(node, false, OneNode)) await other.AppendAsync(new OrderPaid("a", 4));
        await stream.UntilAsync(_ => stream.Values.Count == 4);
        Assert.Equal([1, 2, 3, 4], stream.Values);
    }
}
