using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Queues;

/// <summary>What a package that builds a layer on the queue can ask of it (spec 0126, FR-015, FR-024, FR-031 to FR-036).</summary>
[Trait("Category", "Integration")]
public sealed class QueueLayerTests(QueueFixture fixture) : IClassFixture<QueueFixture> {
    private const string Name = "layer.work";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0126_FR032_AConsumer_HasItsOwnRetryDelay_AndLearnsThatItsMessageWaitsAgain() {
        var layer = new Layer(static _ => AppError.Internal("busy", "layer.busy")) { RetryDelay = static failures => TimeSpan.FromHours(failures) };
        await using var test = await StartAsync(layer);
        var id = await SendAsync(test);

        var info = await WaitsAgainAsync(test, layer, id);
        var wait = Assert.Single(layer.Waits);
        Assert.Equal((id, 1, false, "layer.busy"), (wait.Id, wait.Attempts, wait.Postponed, wait.Error.Code));
        Assert.InRange(wait.DueAt - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(61));
        Assert.Equal((MessageState.Waiting, 1, ErrorKind.Internal, "layer.busy", "busy"),
            (info.State, info.Attempts, info.Error!.Kind, info.Error.Code, info.Error.Message));
        Assert.NotNull(info.StartedAt);
        Assert.Null(info.Postponement);
    }

    [Fact]
    public async Task Spec0126_FR032_AMessagePostponedLongerThanItsConsumerAllows_IsDead_AndSaysHowLongItWaited() {
        var layer = new Layer(static _ => AppError.RetryAfter(TimeSpan.FromHours(2), "The printer is warm.")) { MaxPostponed = TimeSpan.FromHours(3) };
        await using var test = await StartAsync(layer);
        var id = await SendAsync(test);

        var info = await WaitsAgainAsync(test, layer, id);
        Assert.True(Assert.Single(layer.Waits).Postponed);
        Assert.Equal((0, 1, TimeSpan.FromHours(2), "The printer is warm."),
            (info.Attempts, info.Postponement!.Count, info.Postponement.Total, info.Postponement.Reason));
        Assert.Null(info.Error);

        await using (var scope = test.Host.CreateScope()) await scope.Get<IQueueStore>().MoveAsync(id, DateTimeOffset.UtcNow, Ct);
        await test.EmptyAsync();
        var end = Assert.Single(layer.Ends);
        Assert.Equal((MessageOutcome.Dead, QueueErrors.PostponedTooLong), (end.Outcome, end.Error!.Code));
        Assert.Contains("The printer is warm.", end.Error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0126_FR015_AMessageCutOffByTheEndOfItsHost_RunsAgain_UnlessItsConsumerSaysNo(bool again) {
        var started = new TaskCompletionSource();
        var layer = new Layer(async (_, ct) => {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        }) { RunsAgainWhenLost = again };
        await using var test = await StartAsync(layer);
        var id = await SendAsync(test);
        await started.Task.WaitAsync(Ct);

        await test.StopWorkerAsync();

        var info = await FindAsync(test, id);
        if (again) {
            Assert.Equal((MessageState.Waiting, 0), (info!.State, info.Attempts));
            Assert.Empty(layer.Ends);
        }
        else {
            Assert.Null(info);
            var end = Assert.Single(layer.Ends);
            Assert.Equal((MessageOutcome.WorkerLost, QueueErrors.Lost), (end.Outcome, end.Error!.Code));
        }
    }

    [Fact]
    public async Task Spec0126_FR015_ALostAttempt_DoesNotCountAsAFailedOne() {
        var layer = new Layer(static _ => AppError.Internal("no")) { MaxAttempts = 1 };
        await using var test = await StartAsync(layer, start: false);
        var id = await SendAsync(test);
        await using (var scope = test.Host.CreateScope())
            await scope.Session.ExecuteAsync($"UPDATE elarion_queue_messages SET attempt = 1, losses = 1 WHERE id = {id}", Ct);

        await test.StartWorkerAsync();
        await test.EmptyAsync();
        var end = Assert.Single(layer.Ends);
        Assert.Equal((MessageOutcome.Dead, 2, "no"), (end.Outcome, end.Attempts, end.Error!.Message));
    }

    [Fact]
    public async Task Spec0126_FR031_ARunWhoseMessageWasTakenOver_MayNotGoOnWriting() {
        var refused = new TaskCompletionSource<Exception?>();
        var layer = new Layer(async (services, ct) => {
            var message = services.GetRequiredService<IMessageContext>();
            await message.EnsureHeldAsync(ct);
            await services.GetRequiredService<ISqlSession>().ExecuteAsync(
                $"UPDATE elarion_queue_messages SET attempt = attempt + 1, worker_id = {Guid.CreateVersion7()}", ct);
            try {
                await message.EnsureHeldAsync(ct);
                refused.TrySetResult(null);
            }
            catch (Exception ex) {
                refused.TrySetResult(ex);
                throw;
            }

            return null;
        });
        await using var test = await StartAsync(layer);
        await SendAsync(test);

        Assert.NotNull(await refused.Task.WaitAsync(Ct));
        await test.StopWorkerAsync();
        Assert.Empty(layer.Ends);
        Assert.Empty(layer.Waits);
    }

    [Fact]
    public async Task Spec0126_FR033_MergesOfConcurrentSenders_AreAllInTheOneWaitingMessage() {
        await using var test = await StartAsync(new Layer(static _ => null), start: false);
        var outcomes = await Task.WhenAll(Enumerable.Range(1, 12).Select(async number => {
            await using var scope = test.Host.CreateScope();
            return (await scope.Get<IQueueStore>().MergeAsync(
                Message($"{number}") with { Key = "k", OneWaiting = OneWaiting.Replace }, waiting => $"{waiting},{number}", Ct)).Outcome;
        }));

        Assert.Single(outcomes, EnqueueOutcome.Added);
        Assert.Equal(11, outcomes.Count(static outcome => outcome == EnqueueOutcome.Merged));
        var body = await test.Host.ScalarAsync<string>("SELECT body FROM elarion_queue_messages");
        Assert.Equal(Enumerable.Range(1, 12), body.Split(',').Select(int.Parse).Order());
    }

    [Fact]
    public async Task Spec0126_FR034_Messages_AreListedNewestFirstPageByPage_AndCounted() {
        await using var test = await StartAsync(new Layer(static _ => null), start: false);
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++) ids.Add(await SendAsync(test, i % 2 == 0 ? "even" : "odd"));
        await test.SendAsync(new OrderedMessage("other", 1));
        ids.Sort(static (a, b) => b.CompareTo(a));

        await using var scope = test.Host.CreateScope();
        var store = scope.Get<IQueueStore>();
        var filter = new MessageFilter { NamePrefix = "layer.", Limit = 2 };
        var first = await store.ListAsync(filter, Ct);
        var second = await store.ListAsync(filter with { Before = first[^1].Id, Limit = 10 }, Ct);
        Assert.Equal(ids, first.Concat(second).Select(static message => message.Id));
        // The page before a message holds the ones next to it, not the newest of all.
        Assert.Equal(ids[1..3], (await store.ListAsync(filter with { After = ids[3] }, Ct)).Select(static message => message.Id));
        Assert.Equal(["tests.ordered"], (await store.ListAsync(new MessageFilter { ExceptNamePrefix = "layer." }, Ct)).Select(static message => message.Name));
        Assert.Equal(2, (await store.ListAsync(filter with { Key = "odd", Limit = 10 }, Ct)).Count);
        Assert.Empty(await store.ListAsync(filter with { States = [MessageState.Running, MessageState.Dead] }, Ct));
        var count = Assert.Single(await store.CountAsync(filter, Ct));
        Assert.Equal((Name, MessageState.Waiting, 5L), (count.Name, count.State, count.Messages));
        Assert.NotNull(count.OldestDueAt);
    }

    [Fact]
    public async Task Spec0126_FR024_OnlyAWaitingMessage_IsCancelledAsOne() {
        await using var test = await StartAsync(new Layer(static _ => null), start: false);
        var id = await SendAsync(test);
        await using var scope = test.Host.CreateScope();
        var store = scope.Get<IQueueStore>();
        await scope.Session.ExecuteAsync($"UPDATE elarion_queue_messages SET state = 'running' WHERE id = {id}", Ct);
        Assert.Equal(MessageChange.Running, await store.CancelWaitingAsync(id, Ct));
        Assert.False((await store.FindAsync([id], Ct))[0].CancelRequested);
        await scope.Session.ExecuteAsync($"UPDATE elarion_queue_messages SET state = 'dead' WHERE id = {id}", Ct);
        Assert.Equal(MessageChange.NotApplicable, await store.CancelWaitingAsync(id, Ct));
        await scope.Session.ExecuteAsync($"UPDATE elarion_queue_messages SET state = 'waiting' WHERE id = {id}", Ct);
        Assert.Equal(MessageChange.Made, await store.CancelWaitingAsync(id, Ct));
        Assert.Empty(await store.FindAsync([id], Ct));
    }

    [Fact]
    public async Task Spec0122_FR006_OnlyADeadMessage_IsCancelledAsOne() {
        await using var test = await StartAsync(new Layer(static _ => null), start: false);
        var id = await SendAsync(test);
        await using var scope = test.Host.CreateScope();
        var store = scope.Get<IQueueStore>();
        Assert.Equal(MessageChange.NotApplicable, await store.CancelDeadAsync(id, Ct));
        await scope.Session.ExecuteAsync($"UPDATE elarion_queue_messages SET state = 'running' WHERE id = {id}", Ct);
        Assert.Equal(MessageChange.Running, await store.CancelDeadAsync(id, Ct));
        Assert.False((await store.FindAsync([id], Ct))[0].CancelRequested);
        Assert.Null(await scope.Get<IQueueControl>().FindDeadAsync(id, Ct));
        await scope.Session.ExecuteAsync($"UPDATE elarion_queue_messages SET state = 'dead' WHERE id = {id}", Ct);
        Assert.Equal(id, (await scope.Get<IQueueControl>().FindDeadAsync(id, Ct))?.Message.Id);
        Assert.Equal(MessageChange.Made, await store.CancelDeadAsync(id, Ct));
        Assert.Empty(await store.FindAsync([id], Ct));
    }

    [Fact]
    public async Task Spec0126_FR035_AMessageThatFailedAlready_WaitsForItsNextAttempt_WithTheOnesBehindIt() {
        var layer = new Layer(static _ => null) { RetryDelay = static failures => TimeSpan.FromHours(failures) };
        await using var test = await StartAsync(layer);
        var (failed, later) = (InOrder("k") with { Failure = AppError.Internal("busy", "layer.busy"), FailedAttempts = 2 }, InOrder("k"));
        await SendAllAsync(test, [failed, later]);

        var info = await FindAsync(test, failed.Id);
        Assert.Equal((MessageState.Waiting, 2, "layer.busy"), (info!.State, info.Attempts, info.Error!.Code));
        Assert.InRange(info.DueAt - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(119), TimeSpan.FromMinutes(121));
        Assert.Equal(MessageState.Blocked, (await FindAsync(test, later.Id))!.State);
        Assert.Empty(layer.Ends);

        await using (var scope = test.Host.CreateScope()) await scope.Get<IQueueStore>().MoveAsync(failed.Id, DateTimeOffset.UtcNow, Ct);
        await test.WaitAsync(async () => layer.Ends.Count == 2 && await FindAsync(test, later.Id) is null);
        Assert.Equal([(failed.Id, 3), (later.Id, 1)], layer.Ends.Select(static end => (end.Id, end.Attempts)));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    public async Task Spec0126_FR035_AMessageWhoseFailureIsFinal_IsDeadAtOnce_AndItsLayerIsTold(bool lastAttempt, bool goOn, bool keepDead) {
        var layer = new Layer(static _ => null) { MaxAttempts = 3, KeepDead = keepDead };
        await using var test = await StartAsync(layer);
        var failed = InOrder("k") with {
            Failure = lastAttempt ? AppError.Internal("no", "layer.no") : AppError.BusinessRule("no", "layer.no"),
            FailedAttempts = lastAttempt ? 3 : 1, ContinueAfterFailure = goOn
        };
        var later = InOrder("k") with { ContinueAfterFailure = goOn };
        await SendAllAsync(test, [failed, later]);

        Assert.Equal((failed.Id, MessageOutcome.Dead, "layer.no"), (layer.Ends[0].Id, layer.Ends[0].Outcome, layer.Ends[0].Error!.Code));
        Assert.Equal(keepDead ? MessageState.Dead : null, (await FindAsync(test, failed.Id))?.State);
        if (keepDead && !goOn) {
            Assert.Equal(MessageState.Blocked, (await FindAsync(test, later.Id))!.State);
            return;
        }

        await test.WaitAsync(async () => await FindAsync(test, later.Id) is null);
        Assert.Equal([failed.Id, later.Id], layer.Ends.Select(static end => end.Id));
    }

    [Fact]
    public async Task Spec0126_FR036_TheKeysOfAName_AreFound_WhateverTheStateOfTheirMessages() {
        await using var test = await StartAsync(new Layer(static _ => null), start: false);
        await SendAsync(test, "waits");
        await SendAsync(test, "former");
        await SendAllAsync(test, [InOrder("dead") with { Failure = AppError.BusinessRule("no") }, InOrder("dead")]);
        await test.SendAsync(new OrderedMessage("other", 1));
        await using var scope = test.Host.CreateScope();
        await scope.Session.ExecuteAsync($"UPDATE elarion_queue_messages SET name = 'layer.former' WHERE key = 'former'", Ct);

        var found = await scope.Get<IQueueStore>().FindKeysAsync(Name, ["waits", "former", "dead", "other", "none"], Ct);
        Assert.Equal(["dead", "former", "waits"], found.Order(StringComparer.Ordinal));
        Assert.Empty(await scope.Get<IQueueStore>().FindKeysAsync(Name, [], Ct));
    }

    [Fact]
    public async Task Spec0126_FR036_EveryMessageOfAName_IsRemoved_AndItsLayerIsTold() {
        var layer = new Layer(static _ => null) { KeepDead = true };
        await using var test = await StartAsync(layer, start: false);
        await SendAsync(test);
        await SendAllAsync(test, [InOrder("dead") with { Failure = AppError.BusinessRule("no") }, InOrder("dead")]);
        await test.SendAsync(new OrderedMessage("other", 1));

        await using (var scope = test.Host.CreateScope()) Assert.Equal(3, await scope.Get<IQueueStore>().RemoveAllAsync(Name, Ct));
        Assert.Equal(3, layer.Ends.Count(static end => end.Outcome == MessageOutcome.Cancelled));
        Assert.Equal(1, await test.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_queue_messages"));
    }

    [Fact]
    public async Task Spec0126_FR036_ARunningMessageThatIsRemoved_DoesNotCommit() {
        var started = new TaskCompletionSource();
        var goOn = new TaskCompletionSource();
        await using var test = await fixture.StartAsync();
        test.Script.Behavior = async call => {
            await QueueTestHost.WriteAsync(call);
            started.TrySetResult();
            await goOn.Task;
            return Result.Success();
        };
        await test.SendAsync(new SingleMessage("removed", 1));
        await started.Task.WaitAsync(Ct);

        await using (var scope = test.Host.CreateScope()) {
            var name = await test.Host.ScalarAsync<string>("SELECT name FROM elarion_queue_messages");
            Assert.Equal(1, await scope.Get<IQueueStore>().RemoveAllAsync(name, Ct));
        }

        goOn.SetResult();
        await test.StopWorkerAsync();
        Assert.Equal(0, await test.CountAsync("waiting", "running", "dead"));
        Assert.Equal(0, await test.Host.CountBusinessRowsAsync("removed"));
    }

    [Fact]
    public async Task Spec0126_FR037_ALayerThatLocksTheMessagesOfAKey_KeepsThemAsTheyAre_UntilItsTransactionEnds() {
        await using var test = await StartAsync(new Layer(static _ => null), start: false);
        var id = await SendAsync(test, "kept");
        await SendAsync(test, "other");
        await using var scope = test.Host.CreateScope();
        var store = scope.Get<IQueueStore>();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.LockAsync(Name, "kept", Ct));

        await using (var unit = await scope.UnitOfWork.BeginAsync(default, Ct)) {
            // By a former name too, as FindAsync finds it.
            var kept = Assert.Single(await store.LockAsync("layer.former", "kept", Ct));
            Assert.Equal((id, MessageState.Waiting), (kept.Id, kept.State));
            Assert.Equal(1, await FreeAsync());
            await unit.CommitAsync(Ct);
        }

        Assert.Equal(2, await FreeAsync());

        // As a claim, and a worker that takes over the messages of a lost one, look for them.
        Task<long> FreeAsync() => test.Host.ScalarAsync<long>(
            "SELECT count(*) FROM (SELECT 1 FROM elarion_queue_messages FOR UPDATE SKIP LOCKED) m");
    }

    [Fact]
    public async Task Spec0126_FR037_ALayerAndACancel_DoNotWaitForTheTransactionThatHoldsTheMessage() {
        var held = new TaskCompletionSource();
        var goOn = new TaskCompletionSource();
        var layer = new Layer(async (services, ct) => {
            await using var unit = await services.GetRequiredService<IUnitOfWork>().BeginAsync(default, CancellationToken.None);
            await services.GetRequiredService<IMessageContext>().EnsureHeldAsync(CancellationToken.None);
            held.TrySetResult();
            await goOn.Task;
            await unit.CommitAsync(CancellationToken.None);
            return null;
        });
        await using var test = await StartAsync(layer);
        var id = await SendAsync(test, "held");
        await held.Task.WaitAsync(Ct);
        try {
            await using var scope = test.Host.CreateScope();
            await using (var unit = await scope.UnitOfWork.BeginAsync(default, Ct)) {
                var locked = scope.Get<IQueueStore>().LockAsync(Name, "held", Ct).AsTask();
                Assert.Equal(MessageState.Running, Assert.Single(await locked.WaitAsync(TimeSpan.FromSeconds(30), Ct)).State);
                await unit.CommitAsync(Ct);
            }

            var cancelled = scope.Get<IQueueStore>().CancelAsync(id, Ct).AsTask();
            Assert.Equal(MessageChange.Requested, await cancelled.WaitAsync(TimeSpan.FromSeconds(30), Ct));
            Assert.False(goOn.Task.IsCompleted);
        }
        finally {
            goOn.TrySetResult();
        }

        await test.EmptyAsync();
        Assert.Equal(MessageOutcome.Done, Assert.Single(layer.Ends).Outcome);
    }

    // A sender that changed those of other keys too would wait for whoever has locked them, who may wait for the sender.
    [Fact]
    public async Task Spec0126_FR037_ASend_RenamesTheWaitingMessageOfItsOwnKeyOnly() {
        await using var test = await StartAsync(new Layer(static _ => null), start: false);
        await using var scope = test.Host.CreateScope();
        var store = scope.Get<IQueueStore>();
        foreach (var key in new[] { "sent", "merged", "other" })
            await store.EnqueueAsync(Message("old") with { Key = key, OneWaiting = OneWaiting.Keep }, Ct);
        await scope.Session.ExecuteAsync($"UPDATE elarion_queue_messages SET name = {"layer.former"}", Ct);

        var sent = await store.EnqueueAsync(Message("new") with { Key = "sent", OneWaiting = OneWaiting.Replace }, Ct);
        var merged = await store.MergeAsync(Message("new") with { Key = "merged", OneWaiting = OneWaiting.Replace }, static waiting => waiting + "er", Ct);

        Assert.Equal((EnqueueOutcome.Replaced, EnqueueOutcome.Merged), (sent.Outcome, merged.Outcome));
        Assert.Equal("merged:older other:old sent:new", await test.Host.ScalarAsync<string>(
            "SELECT string_agg(key || ':' || body, ' ' ORDER BY key) FROM elarion_queue_messages"));
        Assert.Equal("other", await test.Host.ScalarAsync<string>(
            "SELECT string_agg(key, ' ') FROM elarion_queue_messages WHERE name = 'layer.former'"));
    }

    private static StoredMessage InOrder(string key) => Message("x") with { Key = key, InOrder = true };

    private static async Task SendAllAsync(QueueTestHost test, IReadOnlyList<StoredMessage> messages) {
        await using var scope = test.Host.CreateScope();
        await scope.Get<IQueueStore>().EnqueueManyAsync(messages, Ct);
    }

    private Task<QueueTestHost> StartAsync(Layer layer, bool start = true) {
        return fixture.StartAsync(start: start, services: services => services.AddSingleton(layer.Describe()));
    }

    private static StoredMessage Message(string body) => new() { Id = Guid.CreateVersion7(), Name = Name, Body = body };

    private static async Task<Guid> SendAsync(QueueTestHost test, string? key = null) {
        await using var scope = test.Host.CreateScope();
        var message = Message("x") with { Key = key };
        await scope.Get<IQueueStore>().EnqueueAsync(message, Ct);
        return message.Id;
    }

    private static async Task<MessageInfo?> FindAsync(QueueTestHost test, Guid id) {
        await using var scope = test.Host.CreateScope();
        return (await scope.Get<IQueueStore>().FindAsync([id], Ct)).SingleOrDefault();
    }

    // The layer is told in the transaction that lets the message wait, so until that commits the message still runs.
    private static async Task<MessageInfo> WaitsAgainAsync(QueueTestHost test, Layer layer, Guid id) {
        MessageInfo? info = null;
        await test.WaitAsync(async () => layer.Waits.Count > 0 && (info = await FindAsync(test, id))?.State == MessageState.Waiting);
        return info!;
    }

    private sealed class Layer(Func<IServiceProvider, CancellationToken, Task<AppError?>> handle) {
        private readonly List<MessageEnd> _ends = [];
        private readonly List<MessageWait> _waits = [];

        public Layer(Func<IServiceProvider, AppError?> handle) : this((services, _) => Task.FromResult(handle(services))) {
        }

        public int MaxAttempts { get; init; } = 10;
        public bool KeepDead { get; init; }
        public Func<int, TimeSpan>? RetryDelay { get; init; }
        public TimeSpan? MaxPostponed { get; init; }
        public bool RunsAgainWhenLost { get; init; } = true;
        public IReadOnlyList<MessageEnd> Ends => Read(_ends);
        public IReadOnlyList<MessageWait> Waits => Read(_waits);

        public QueueHandlerDescriptor Describe() {
            return new QueueHandlerDescriptor {
                Name = Name, Aliases = ["layer.former"], KeepDead = KeepDead, MaxAttempts = MaxAttempts, RetryDelay = RetryDelay, MaxPostponed = MaxPostponed,
                RunsAgainWhenLost = RunsAgainWhenLost,
                OpenAsync = static (_, messages, _) => new ValueTask<object>(messages[0]),
                DispatchAsync = async (services, _, ct) => await handle(services, ct),
                EndedAsync = (_, end, _) => Add(_ends, end),
                WaitsAgainAsync = (_, wait, _) => Add(_waits, wait)
            };
        }

        private static ValueTask Add<T>(List<T> list, T item) {
            lock (list) list.Add(item);
            return ValueTask.CompletedTask;
        }

        private static List<T> Read<T>(List<T> list) {
            lock (list) return [.. list];
        }
    }
}
