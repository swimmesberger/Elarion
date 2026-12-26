using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Queues;

/// <summary>What a package that builds a layer on the queue can ask of it (spec 0112, FR-015, FR-024, FR-031 to FR-034).</summary>
[Trait("Category", "Integration")]
public sealed class QueueLayerTests(QueueFixture fixture) : IClassFixture<QueueFixture> {
    private const string Name = "layer.work";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0112_FR032_AConsumer_HasItsOwnRetryDelay_AndLearnsThatItsMessageWaitsAgain() {
        var layer = new Layer(static _ => AppError.Internal("busy", "layer.busy")) { RetryDelay = static failures => TimeSpan.FromHours(failures) };
        await using var test = await StartAsync(layer);
        var id = await SendAsync(test);

        await test.WaitAsync(() => Task.FromResult(layer.Waits.Count == 1));
        var wait = layer.Waits[0];
        Assert.Equal((id, 1, false, "layer.busy"), (wait.Id, wait.Attempts, wait.Postponed, wait.Error.Code));
        Assert.InRange(wait.DueAt - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(61));
        var info = await FindAsync(test, id);
        Assert.Equal((MessageState.Waiting, 1, ErrorKind.Internal, "layer.busy", "busy"),
            (info!.State, info.Attempts, info.Error!.Kind, info.Error.Code, info.Error.Message));
        Assert.NotNull(info.StartedAt);
        Assert.Null(info.Postponement);
    }

    [Fact]
    public async Task Spec0112_FR032_AMessagePostponedLongerThanItsConsumerAllows_IsDead_AndSaysHowLongItWaited() {
        var layer = new Layer(static _ => AppError.RetryAfter(TimeSpan.FromHours(2), "The printer is warm.")) { MaxPostponed = TimeSpan.FromHours(3) };
        await using var test = await StartAsync(layer);
        var id = await SendAsync(test);

        await test.WaitAsync(() => Task.FromResult(layer.Waits.Count == 1));
        Assert.True(layer.Waits[0].Postponed);
        var info = await FindAsync(test, id);
        Assert.Equal((0, 1, TimeSpan.FromHours(2), "The printer is warm."),
            (info!.Attempts, info.Postponement!.Count, info.Postponement.Total, info.Postponement.Reason));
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
    public async Task Spec0112_FR015_AMessageCutOffByTheEndOfItsHost_RunsAgain_UnlessItsConsumerSaysNo(bool again) {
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
    public async Task Spec0112_FR015_ALostAttempt_DoesNotCountAsAFailedOne() {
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
    public async Task Spec0112_FR031_ARunWhoseMessageWasTakenOver_MayNotGoOnWriting() {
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
    public async Task Spec0112_FR033_MergesOfConcurrentSenders_AreAllInTheOneWaitingMessage() {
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
    public async Task Spec0112_FR034_Messages_AreListedNewestFirstPageByPage_AndCounted() {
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
        Assert.Equal(2, (await store.ListAsync(filter with { Key = "odd", Limit = 10 }, Ct)).Count);
        Assert.Empty(await store.ListAsync(filter with { States = [MessageState.Running, MessageState.Dead] }, Ct));
        var count = Assert.Single(await store.CountAsync(filter, Ct));
        Assert.Equal((Name, MessageState.Waiting, 5L), (count.Name, count.State, count.Messages));
        Assert.NotNull(count.OldestDueAt);
    }

    [Fact]
    public async Task Spec0112_FR024_OnlyAWaitingMessage_IsCancelledAsOne() {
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

    private sealed class Layer(Func<IServiceProvider, CancellationToken, Task<AppError?>> handle) {
        private readonly List<MessageEnd> _ends = [];
        private readonly List<MessageWait> _waits = [];

        public Layer(Func<IServiceProvider, AppError?> handle) : this((services, _) => Task.FromResult(handle(services))) {
        }

        public int MaxAttempts { get; init; } = 10;
        public Func<int, TimeSpan>? RetryDelay { get; init; }
        public TimeSpan? MaxPostponed { get; init; }
        public bool RunsAgainWhenLost { get; init; } = true;
        public IReadOnlyList<MessageEnd> Ends => Read(_ends);
        public IReadOnlyList<MessageWait> Waits => Read(_waits);

        public QueueHandlerDescriptor Describe() {
            return new QueueHandlerDescriptor {
                Name = Name, KeepDead = false, MaxAttempts = MaxAttempts, RetryDelay = RetryDelay, MaxPostponed = MaxPostponed,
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
