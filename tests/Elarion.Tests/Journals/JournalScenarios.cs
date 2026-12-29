using Elarion.Abstractions;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Journals;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Journals;

[Trait("Category", "Integration")]
public sealed class PostgreSqlJournalTests(JournalFixture fixture) : JournalScenarios, IClassFixture<JournalFixture> {
    protected override Task<JournalNode> StartAsync(bool start = true, Action<IServiceCollection>? services = null) {
        return fixture.StartAsync(start: start, services: services);
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlEfJournalTests(JournalFixture fixture) : JournalScenarios, IClassFixture<JournalFixture> {
    protected override Task<JournalNode> StartAsync(bool start = true, Action<IServiceCollection>? services = null) {
        return fixture.StartAsync(StoreHost.EntityFrameworkCore, start, services);
    }
}

public sealed class SqliteJournalTests(JournalSqliteFixture fixture) : JournalScenarios, IClassFixture<JournalSqliteFixture> {
    protected override Task<JournalNode> StartAsync(bool start = true, Action<IServiceCollection>? services = null) {
        return fixture.StartAsync(start, services);
    }

    [Fact]
    public async Task Spec0113_FR012_ARenewalThatWaitedForTheWriter_LastsALeaseFromThen() {
        await using var node = await StartAsync(false);
        node.Options.LeaseDuration = TimeSpan.FromSeconds(2);
        await node.StartAsync();
        await SqliteLeases.AssertRenewalLastsAsync(node.Host, new SqlStatement($"SELECT lease_until FROM elarion_journal_workers"),
            node.Options.LeaseDuration, TestContext.Current.CancellationToken);
    }

    // ADR-0322: another process may write to the file without a word, so the only node of a host looks as often as ever.
    [Fact]
    public async Task TheOnlyNode_DoesNotRest() {
        await using var node = await StartAsync(services: static services => services.AddElarionNodeHints(static options => options.SeveralNodes = false));
        var polls = node.Worker.Polls;
        await node.WaitAsync(() => Task.FromResult(node.Worker.Polls > polls + 5));

        Assert.False(node.Worker.Rests);
        Assert.Equal(JournalStoreWorker.UpkeepInterval, node.Worker.UpkeepWithoutConsumers);
    }

    // The renewal waits for the file as every writer does, and in no order: beside consumers that write one after the other it may
    // not get it for many leases. What the worker writes meanwhile keeps the lease.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0113_FR012_TheNumberingAndTheEndOfACall_RenewTheLeaseAlong(bool transactional) {
        await using var node = await StartAsync(false);
        // The renewal itself comes after twelve minutes, and no poll writes how far the slices are, so neither is what this test
        // sees. An append wakes the worker.
        node.Options.LeaseDuration = TimeSpan.FromHours(1);
        node.Options.PollingInterval = TimeSpan.FromMinutes(5);
        await node.StartAsync();
        var (consumer, other) = transactional ? ("note-copy", "note-outside") : ("note-outside", "note-copy");
        await node.WaitAsync(() => Task.FromResult(node.Worker.SliceCount == 64));
        // The end of its call would renew the lease too.
        await node.ControlAsync(control => control.PauseAsync(other, ct: TestContext.Current.CancellationToken));
        var numbered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Script.Behavior = async call => {
            numbered.TrySetResult(await HoldsLeaseAsync(node));
            // In the consumer's transaction where it has one, which the move of the position is part of.
            await EndLeaseAsync(call.Services.GetRequiredService<ISqlSession>());
            return Result.Success();
        };
        await using (var scope = node.Host.CreateScope()) {
            await EndLeaseAsync(scope.Session);
            await scope.Get<IJournal<NoteEntry>>().AppendAsync(new NoteEntry("n", 1), TestContext.Current.CancellationToken);
        }

        await node.WaitAsync(async () =>
            await node.ValueAsync<long>(new SqlStatement($"SELECT max(position) FROM elarion_journal_slices WHERE consumer = {consumer}")) == 1);
        Assert.True(await numbered.Task, "The numbering renewed the lease.");
        Assert.True(await HoldsLeaseAsync(node), "The end of the call renewed the lease.");
    }

    // A worker that missed renewals gets no slices before its lease is over, so both times have to move.
    private static Task EndLeaseAsync(ISqlSession session) {
        var over = DateTimeOffset.UtcNow.AddMinutes(-1);
        return session.ExecuteAsync($"UPDATE elarion_journal_workers SET silent_from = {over}, lease_until = {over}",
            TestContext.Current.CancellationToken);
    }

    private static async Task<bool> HoldsLeaseAsync(JournalNode node) {
        var now = DateTimeOffset.UtcNow;
        return await node.ValueAsync<long>(
            new SqlStatement($"SELECT count(*) FROM elarion_journal_workers WHERE silent_from > {now} AND lease_until > {now}")) == 1;
    }

    [Fact]
    public async Task Spec0113_FR012_NodesWhoseConsumersWriteOneAfterTheOther_KeepTheirSlices() {
        // Twenty calls at a time wait for the one writer's place, and so do the renewals of the two leases, in no order: one may
        // wait for many leases, while its node ends one call after the other.
        await using var first = await fixture.StartAsync(false, static services => services.AddSingleton<ILoggerProvider, JobLogs>());
        await using var second = fixture.Join(first, static services => services.AddSingleton<ILoggerProvider, JobLogs>());
        JournalNode[] nodes = [first, second];
        foreach (var node in nodes) {
            node.Options.LeaseDuration = TimeSpan.FromSeconds(2);
            node.Script.Behavior = static async call => {
                await JournalNode.WriteAsync(call);
                await Task.Delay(TimeSpan.FromMilliseconds(150), call.Token);
                return Result.Success();
            };
            await node.StartAsync();
        }

        await first.WaitAsync(() => Task.FromResult(first.Worker.SliceCount == 32 && second.Worker.SliceCount == 32));
        await first.AppendAsync([.. Enumerable.Range(1, 40).Select(static number => new OrderPaid($"k{number}", number))]);
        await first.DoneAsync("order-state", "order-paid");

        Assert.Empty(nodes.SelectMany(static node => node.Host.Services.GetServices<ILoggerProvider>().OfType<JobLogs>().Single().Entries)
            .Where(static entry => entry.Level >= LogLevel.Warning).Select(static entry => entry.Message));
        foreach (var consumer in new[] { "order-state", "order-paid" })
            Assert.Equal(Enumerable.Range(1, 40), nodes.SelectMany(node => node.Got(consumer)).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0113_FR012_AWorkerThatDied_IsReplaced_AlsoWhileACallGoesOn(bool busy) {
        // The one that lives lets the other have the file before it takes the slices, but not for as long as its own calls run.
        await using var node = await fixture.StartAsync(false);
        await using var dead = fixture.Join(node);
        node.Options.LeaseDuration = dead.Options.LeaseDuration = TimeSpan.FromSeconds(2);
        await node.StartAsync();
        await dead.StartAsync();
        await node.WaitAsync(() => Task.FromResult(node.Worker.SliceCount == 32 && dead.Worker.SliceCount == 32));
        using var held = new CancellationTokenSource();
        node.Script.Behavior = dead.Script.Behavior = async call => {
            if (call.Consumer != "note-outside") return Result.Success();

            await Task.WhenAny(Task.Delay(Timeout.Infinite, held.Token));
            return Result.Success();
        };
        if (busy) {
            await using var scope = node.Host.CreateScope();
            await scope.Get<IJournal<NoteEntry>>().AppendManyAsync([.. Enumerable.Range(1, 40).Select(static number => new NoteEntry("n", number))],
                TestContext.Current.CancellationToken);
            await node.WaitAsync(() => Task.FromResult(node.Got("note-outside").Count > 0));
        }

        dead.Worker.Crash();
        await node.AppendAsync([.. Enumerable.Range(1, 60).Select(static number => new OrderPaid($"k{number}", number))]);
        await node.WaitAsync(() => Task.FromResult(node.Worker.SliceCount == 64));
        await held.CancelAsync();
        await node.DoneAsync("order-state", "order-paid");
    }
}

/// <summary>What a journal does on every database (spec 0113, FR-028).</summary>
public abstract class JournalScenarios {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract Task<JournalNode> StartAsync(bool start = true, Action<IServiceCollection>? services = null);

    // ---- Appending ----

    [Fact]
    public async Task Spec0113_FR005_AnEntryExistsExactlyWhenItsTransactionCommits() {
        await using var node = await StartAsync();
        node.Script.Behavior = JournalNode.WriteAsync;
        await using (var scope = node.Host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<IJournal<OrderEntry>>().AppendAsync(new OrderPaid("undone", 1), Ct);
        }

        await using (var scope = node.Host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<IJournal<OrderEntry>>().AppendAsync(new OrderPlaced("a", 1, 9.5m), Ct);
            await unit.CommitAsync(Ct);
        }

        await node.AppendAsync(new OrderPaid("a", 2));
        await node.DoneAsync("order-state", "order-paid");
        Assert.Equal([1, 2], node.Got("order-state"));
        Assert.Equal([2], node.Got("order-paid"));
        Assert.Equal(2, await node.Host.CountBusinessRowsAsync("order-state"));
        Assert.Equal(1, await node.Host.CountBusinessRowsAsync("order-paid"));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(200)]
    public async Task Spec0113_FR006_FR007_FR011_ManyEntriesOfManyKeys_AreNumberedWithoutHoles_AndReadInTheOrderOfTheirKey(int keys) {
        await using var node = await StartAsync();
        await node.AppendAsync([.. Enumerable.Range(1, 3000).Select(number => new OrderPaid($"k{number % keys}", number))]);
        await node.DoneAsync("order-state", "order-paid");
        foreach (var consumer in new[] { "order-state", "order-paid" }) {
            Assert.Equal(3000, node.Got(consumer).Count);
            for (var key = 0; key < keys; key++) {
                var got = node.Got(consumer, $"k{key}");
                Assert.Equal(got.Order(), got);
            }
        }

        Assert.Equal((3000L, 1L, 3000L), (
            await node.ValueAsync<long>(new SqlStatement($"SELECT count(DISTINCT number) FROM elarion_journal_entries")),
            await node.ValueAsync<long>(new SqlStatement($"SELECT min(number) FROM elarion_journal_entries")),
            await node.ValueAsync<long>(new SqlStatement($"SELECT max(number) FROM elarion_journal_entries"))));
    }

    [Fact]
    public async Task Spec0113_FR001_FR004_AnEntryIsReadByItsName_AlsoByAFormerOne_AndAnUnknownOneIsNotPassedOver() {
        await using var node = await StartAsync(start: false);
        await using (var scope = node.Host.CreateScope())
            await scope.Get<IJournalStore>().AppendAsync("orders", [
                new NewEntry { Id = Guid.CreateVersion7(), Name = "paid-before", Key = "a", Body = """{"order":"a","number":7}""" },
                new NewEntry { Id = Guid.CreateVersion7(), Name = "shipped", Key = "b", Body = """{"order":"b","number":8}""" }
            ], Ct);
        await node.StartAsync();
        // It waits for a build that knows the name (spec 0161, FR-016).
        await node.WaitAsync(async () => await node.InfoAsync("order-state") is { End: 2, Behind: 0, Waiting: 1, Dead: 0 });
        Assert.Equal([7], node.Got("order-state"));
        await node.DoneAsync("order-paid");
        Assert.Equal([7], node.Got("order-paid"));
        await using var other = node.Host.CreateScope();
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.Get<IJournalStore>().AppendAsync("nobody", [], Ct).AsTask());
    }

    // ---- Consuming ----

    [Fact]
    public async Task Spec0113_FR013_TheIdIsTheSameInEveryAttempt_AndAnotherForEachConsumer() {
        await using var node = await StartAsync();
        var failures = 0;
        node.Script.Behavior = call => call.Consumer == "order-paid" && Interlocked.Increment(ref failures) <= 2
            ? throw new InvalidOperationException("not yet")
            : Task.FromResult(Result.Success());
        await node.AppendAsync(new OrderPaid("a", 1));
        await node.DoneAsync("order-state", "order-paid");
        var paid = node.Script.Calls.Where(static call => call.Consumer == "order-paid").ToArray();
        Assert.Equal([1, 2, 3], paid.Select(static call => call.Attempt));
        Assert.Single(paid.Select(static call => call.Ids[0]).Distinct());
        Assert.NotEqual(paid[0].Ids[0], node.Script.Calls.First(static call => call.Consumer == "order-state").Ids[0]);
    }

    [Fact]
    public async Task Spec0113_FR014_ANewConsumer_StartsWhereItSays_FromWhenTheFirstNodeKnewIt() {
        await using var node = await StartAsync(start: false);
        // The append makes the consumers known, so this very entry is behind the end that is stored for them.
        await node.AppendAsync(new OrderPaid("a", 1));
        await node.StartAsync();
        await node.DoneAsync("order-state", "order-paid");
        Assert.Equal([1], node.Got("order-state"));
        Assert.Equal([1], node.Got("order-paid"));
    }

    [Fact]
    public async Task Spec0113_FR002_ConsumersOfOneType_EachRunTheirOwnHandler() {
        await using var node = await StartAsync();
        await using (var scope = node.Host.CreateScope())
            await scope.Get<IJournal<NoteEntry>>().AppendManyAsync([.. Enumerable.Range(1, 5).Select(static number => new NoteEntry("n", number))], Ct);
        await node.DoneAsync("note-outside", "note-copy");
        Assert.Equal([1, 2, 3, 4, 5], node.Got("note-outside").Order());
        Assert.Equal([1, 2, 3, 4, 5], node.Got("note-copy").Order());
    }

    [Fact]
    public async Task Spec0113_FR002_AConsumerWithoutATransaction_MovesItsPositionAfterItsCall() {
        await using var node = await StartAsync();
        node.Script.Behavior = static call => Task.FromResult<Result>(
            call.Consumer != "note-outside" || call.Services.GetRequiredService<ISqlSession>().CurrentTransaction is null ? Result.Success() : AppError.BusinessRule("a transaction"));
        await using (var scope = node.Host.CreateScope())
            await scope.Get<IJournal<NoteEntry>>().AppendManyAsync([.. Enumerable.Range(1, 40).Select(static number => new NoteEntry("n", number))], Ct);
        await node.DoneAsync("note-outside");
        Assert.Equal(Enumerable.Range(1, 40), node.Got("note-outside").Order());
        Assert.Equal(0, (await node.InfoAsync("note-outside")).Dead);
    }

    // ---- Failing ----

    [Fact]
    public async Task Spec0113_FR018_FR019_ABatchThatFails_IsHalved_AndTheEntryMovesAsideWithTheLaterOnesOfItsKey() {
        await using var node = await StartAsync();
        node.Script.Behavior = static call => call.Consumer == "order-state" && Enumerable.Range(0, call.Numbers.Count)
            .Any(i => call.Keys[i] == "bad" && call.Numbers[i] == 2)
            ? Task.FromResult<Result>(AppError.BusinessRule("no"))
            : JournalNode.WriteAsync(call);
        await node.AppendAsync([.. JournalNode.Paid("bad", 4), .. JournalNode.Paid("good", 20)]);
        await node.WaitAsync(async () => await node.InfoAsync("order-state") is { End: 24, Behind: 0, Dead: 1, Waiting: 2 });
        // The others are done, once each, although their batch rolled back at first.
        await node.WaitAsync(async () => await node.Host.CountBusinessRowsAsync("order-state") == 21);

        // A later entry of the key stands behind the dead one, too, and goes on once an operator sends it again.
        await node.AppendAsync(new OrderPaid("bad", 5), new OrderPaid("good", 21));
        await node.WaitAsync(async () => await node.InfoAsync("order-state") is { End: 26, Behind: 0, Dead: 1, Waiting: 3 });
        node.Script.Behavior = JournalNode.WriteAsync;
        await using (var scope = node.Host.CreateScope()) {
            var queue = scope.Get<IQueueStore>();
            var dead = await queue.ListAsync(new MessageFilter { Names = [(await node.InfoAsync("order-state")).PrivateQueue], States = [MessageState.Dead] }, Ct);
            Assert.Equal(MessageChange.Made, await queue.RetryAsync(dead.Single().Id, Ct));
        }

        await node.DoneAsync("order-state", "order-paid");
        Assert.Equal(26, await node.Host.CountBusinessRowsAsync("order-state"));
        Assert.Equal([3, 4, 5], node.Got("order-state", "bad").TakeLast(3));

        // Nothing is left of the failure, so the key is read directly again.
        await node.AppendAsync(new OrderPaid("bad", 6));
        await node.DoneAsync("order-state", "order-paid");
        Assert.Equal(6, node.Got("order-state", "bad")[^1]);
    }

    [Fact]
    public async Task Spec0113_FR019_OneEntryOfABatchFailsAlone_AndTheWritesOfTheOthersStay() {
        await using var node = await StartAsync();
        node.Script.Behavior = static async call => {
            if (call.Consumer != "order-state" || call.Fail is null) return Result.Success();

            for (var i = 0; i < call.Numbers.Count; i++)
                if (call.Numbers[i] == 3) call.Fail(i, AppError.BusinessRule("no"));
            return await JournalNode.WriteAsync(call);
        };
        await node.AppendAsync(JournalNode.Paid("a", 8));
        await node.WaitAsync(async () => await node.InfoAsync("order-state") is { End: 8, Behind: 0, Dead: 1 });
        Assert.Equal(8, node.Got("order-state").Count);
        Assert.Equal(8, await node.Host.CountBusinessRowsAsync("order-state"));
    }

    [Fact]
    public async Task Spec0113_FR017_AnEntryIsDead_AfterItsAttempts_OrAtOnceWhenItsErrorAllowsNoOther() {
        await using var node = await StartAsync();
        node.Script.Behavior = static call => call.Consumer != "order-paid"
            ? Task.FromResult(Result.Success())
            : call.Keys[0] == "broken"
                ? throw new InvalidOperationException("broken")
                : Task.FromResult<Result>(AppError.Validation("never"));
        await node.AppendAsync(new OrderPaid("broken", 1), new OrderPaid("refused", 2));
        await node.WaitAsync(async () => await node.InfoAsync("order-paid") is { End: 2, Behind: 0, Dead: 2 });
        Assert.Equal((3, 1), (node.Got("order-paid", "broken").Count, node.Got("order-paid", "refused").Count));
        await using var scope = node.Host.CreateScope();
        var dead = await scope.Get<IQueueStore>().ListAsync(new MessageFilter { NamePrefix = "journal:", States = [MessageState.Dead] }, Ct);
        Assert.Equal([1, 3], dead.Select(static message => message.Attempts).Order());
    }

    [Fact]
    public async Task Spec0113_FR020_RetryAfter_LetsTheSameEntryWait_WithoutAnAttempt() {
        await using var node = await StartAsync();
        var asked = 0;
        node.Script.Behavior = call => Task.FromResult<Result>(call.Consumer == "order-paid" && Interlocked.Increment(ref asked) == 1
            ? AppError.RetryAfter(TimeSpan.FromSeconds(1), "busy")
            : Result.Success());
        await node.AppendAsync(JournalNode.Paid("a", 3));
        await node.WaitAsync(async () => await node.InfoAsync("order-paid") is { HeldUntil: not null, HoldReason: "busy" });
        await node.DoneAsync("order-state", "order-paid");
        Assert.Equal([1, 1, 2, 3], node.Got("order-paid"));
        Assert.All(node.Script.Calls, static call => Assert.Equal(1, call.Attempt));
        Assert.Null((await node.InfoAsync("order-paid")).HeldUntil);
    }

    [Fact]
    public async Task Spec0113_FR021_AConsumerThatFailsForEveryEntry_Waits_AndKeepsTheJournalOutOfItsDeadMessages() {
        await using var node = await StartAsync();
        node.Options.RetryDelay = static _ => TimeSpan.FromSeconds(2);
        node.Script.Behavior = static call => Task.FromResult<Result>(call.Consumer == "order-paid" ? AppError.BusinessRule("down") : Result.Success());
        await node.AppendAsync([.. Enumerable.Range(1, 500).Select(static number => new OrderPaid($"k{number}", number))]);
        await node.WaitAsync(async () => await node.InfoAsync("order-paid") is { HeldUntil: not null });
        await Task.Delay(500, Ct);
        var info = await node.InfoAsync("order-paid");
        // Three, and those that ran beside the third.
        Assert.InRange(info.Dead, 3, 20);

        node.Script.Behavior = static _ => Task.FromResult(Result.Success());
        await node.ControlAsync(static control => control.ResumeAsync("order-paid", Ct));
        await node.DoneAsync("order-paid");
        Assert.Equal(500, node.Got("order-paid").Distinct().Count());
    }

    // ---- Steering ----

    [Fact]
    public async Task Spec0113_FR026_APausedConsumer_GetsNothing_UntilItIsResumed() {
        await using var node = await StartAsync();
        await node.AppendAsync(new OrderPaid("a", 1));
        await node.DoneAsync("order-state", "order-paid");
        await node.ControlAsync(static control => control.PauseAsync("order-state", "looking", Ct));
        await node.AppendAsync(new OrderPaid("a", 2));
        await node.DoneAsync("order-paid");
        await Task.Delay(200, Ct);
        Assert.Equal([1], node.Got("order-state"));
        Assert.True(await node.InfoAsync("order-state") is { Behind: 1, PauseNote: "looking", PausedAt: not null, IsConsumed: true, Journal: "orders" });

        await node.ControlAsync(static control => control.ResumeAsync("order-state", Ct));
        await node.DoneAsync("order-state");
        Assert.Equal([1, 2], node.Got("order-state"));
        await using var scope = node.Host.CreateScope();
        Assert.False(await scope.Get<IJournalControl>().PauseAsync("nobody", ct: Ct));
    }

    [Fact]
    public async Task Spec0113_FR023_AResetConsumer_ReadsAgain_AndNothingOfItsFailuresIsLeft() {
        await using var node = await StartAsync();
        node.Script.Behavior = static call => Task.FromResult<Result>(call.Consumer == "order-state" && call.Keys.Contains("bad")
            ? AppError.BusinessRule("wrong")
            : Result.Success());
        await node.AppendAsync(JournalNode.Paid("bad", 3));
        await node.AppendAsync(JournalNode.Paid("good", 3));
        await node.WaitAsync(async () => await node.InfoAsync("order-state") is { End: 6, Behind: 0, Dead: 1, Waiting: 2 });
        var before = node.Script.Calls.Count;
        node.Script.Behavior = JournalNode.WriteAsync;
        await node.ControlAsync(static control => control.ResetAsync("order-state", JournalStart.Beginning, Ct));
        await node.WaitAsync(async () => await node.InfoAsync("order-state") is { Behind: 0, Dead: 0, Waiting: 0 });
        Assert.Equal(6, await node.Host.CountBusinessRowsAsync("order-state"));
        var again = node.Script.Calls.Skip(before).Where(static call => call.Consumer == "order-state").ToArray();
        Assert.Equal([1, 2, 3], again.SelectMany(static call => call.Numbers.Where((_, i) => call.Keys[i] == "bad")));

        // From the end: what waits is passed over.
        await node.ControlAsync(static control => control.PauseAsync("order-state", ct: Ct));
        await node.AppendAsync(new OrderPaid("good", 4));
        await node.ControlAsync(static control => control.ResetAsync("order-state", JournalStart.End, Ct));
        await node.ControlAsync(static control => control.ResumeAsync("order-state", Ct));
        await node.AppendAsync(new OrderPaid("good", 5));
        await node.DoneAsync("order-state");
        Assert.Equal(5, node.Got("order-state")[^1]);
        Assert.DoesNotContain(4, node.Got("order-state"));
    }

    // ---- Forgetting ----

    [Fact]
    public async Task Spec0113_FR024_OldEntriesGo_OnceEveryConsumerReadThem() {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var node = await StartAsync(services: services => services.AddSingleton<TimeProvider>(clock));
        await node.AppendAsync(JournalNode.Paid("a", 3));
        await node.DoneAsync("order-state", "order-paid");
        clock.Advance(TimeSpan.FromDays(2));
        await node.ControlAsync(static control => control.PauseAsync("order-paid", ct: Ct));
        await node.AppendAsync(JournalNode.Paid("a", 3, 4)); // A new part; the first one ended now.
        await node.DoneAsync("order-state");

        clock.Advance(TimeSpan.FromDays(9.9));
        await node.Worker.TidyAsync(Ct);
        Assert.Equal(6, await CountAsync(node));
        clock.Advance(TimeSpan.FromDays(0.2));
        await node.Worker.TidyAsync(Ct);
        Assert.Equal(3, await CountAsync(node));
        Assert.Equal(1, await node.ValueAsync<long>(new SqlStatement($"SELECT count(*) FROM elarion_journal_parts WHERE journal = {"orders"}")));

        // The second part ended, although nothing was appended meanwhile. It stays while the paused consumer has not read it.
        clock.Advance(TimeSpan.FromDays(11));
        await node.Worker.TidyAsync(Ct);
        Assert.Equal(3, await CountAsync(node));
        await node.ControlAsync(static control => control.ResumeAsync("order-paid", Ct));
        await node.DoneAsync("order-paid");
        await node.Worker.TidyAsync(Ct);
        Assert.Equal(0, await CountAsync(node));
        Assert.Equal([1, 2, 3, 4, 5, 6], node.Got("order-paid"));

        // The numbers go on.
        await node.AppendAsync(new OrderPaid("a", 7));
        await node.DoneAsync("order-state", "order-paid");
        Assert.Equal(7, await node.ValueAsync<long>(new SqlStatement($"SELECT number FROM elarion_journal_entries")));
    }

    [Fact]
    public async Task Spec0113_FR025_AConsumerThatIsTooFarBehind_LosesEntries_SaysWhich_AndGoesOnWhenItIsTold() {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var node = await StartAsync(services: services => services.AddSingleton<TimeProvider>(clock));
        await node.AppendAsync(new OrderPaid("a", 1));
        await node.DoneAsync("order-state", "order-paid");
        await node.ControlAsync(static control => control.PauseAsync("order-paid", ct: Ct));
        await node.AppendAsync(JournalNode.Paid("a", 3, 2));
        await node.DoneAsync("order-state");
        clock.Advance(TimeSpan.FromDays(2));
        await node.AppendAsync(JournalNode.Paid("a", 2, 5));
        await node.DoneAsync("order-state");
        clock.Advance(TimeSpan.FromDays(19.9));
        await node.Worker.TidyAsync(Ct);
        Assert.Null((await node.InfoAsync("order-paid")).LostTo);
        clock.Advance(TimeSpan.FromDays(0.2));
        await node.Worker.TidyAsync(Ct);

        Assert.True(await node.InfoAsync("order-paid") is { LostFrom: 2, LostTo: 4, Behind: 2 });
        Assert.Equal(2, await CountAsync(node));
        await node.AppendAsync(new OrderPaid("a", 7));
        await node.DoneAsync("order-state");
        await Task.Delay(200, Ct);
        Assert.Equal([1], node.Got("order-paid"));
        await node.ControlAsync(static control => control.ResumeAsync("order-paid", Ct));
        await node.DoneAsync("order-paid");
        Assert.Equal([1, 5, 6, 7], node.Got("order-paid"));
        Assert.Null((await node.InfoAsync("order-paid")).LostTo);
    }

    private static Task<long> CountAsync(JournalNode node) {
        return node.ValueAsync<long>(new SqlStatement($"SELECT count(*) FROM elarion_journal_entries"));
    }
}
