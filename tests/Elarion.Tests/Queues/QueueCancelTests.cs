using Elarion.Abstractions;
using Elarion.Abstractions.Queues;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Queues;

/// <summary>Stopping a message that runs, and a layer that keeps no dead ones (spec 0126, FR-024, FR-025, FR-030).</summary>
[Trait("Category", "Integration")]
public sealed class QueueCancelTests(QueueFixture fixture) : IClassFixture<QueueFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0126_FR030_ARunningMessage_IsAskedToStop_AndEndsAsCancelled(bool fromAnotherNode) {
        await using var test = await fixture.StartAsync();
        await using var peer = fixture.CreatePeer(test.Host);
        var started = new TaskCompletionSource();
        var asked = new TaskCompletionSource();
        test.Script.Behavior = async call => {
            await QueueTestHost.WriteAsync(call);
            started.TrySetResult();
            try {
                await Task.Delay(Timeout.Infinite, call.Token);
            }
            finally {
                // Still running until the test has asked for both changes, however fast the request to stop arrives.
                await asked.Task;
            }

            return Result.Success();
        };
        var id = await test.JobAsync(new SettleInvoice.Command("stopped", 1));
        await started.Task.WaitAsync(Ct);

        try {
            await using var scope = (fromAnotherNode ? peer : test.Host).CreateScope();
            Assert.Equal(MessageChange.Requested, await scope.Get<IQueueStore>().CancelAsync(id, Ct));
            Assert.Equal(MessageChange.Running, await scope.Get<IQueueStore>().MoveAsync(id, DateTimeOffset.UtcNow, Ct));
        }
        finally {
            asked.TrySetResult();
        }

        await test.EmptyAsync();
        Assert.Equal("cancelled", await test.JobStateAsync(id));
        Assert.Equal(0, await test.Host.CountBusinessRowsAsync("stopped"));
        Assert.Single(test.Script.Calls);
    }

    [Theory]
    [InlineData(true, "succeeded")]
    [InlineData(false, "cancelled")]
    public async Task Spec0126_FR030_AHandlerThatDoesNotStop_DecidesTheEndByASuccessOnly(bool succeeds, string state) {
        await using var test = await fixture.StartAsync();
        var started = new TaskCompletionSource();
        var goOn = new TaskCompletionSource();
        test.Script.Behavior = async _ => {
            started.TrySetResult();
            await goOn.Task;
            return succeeds ? Result.Success() : AppError.Internal("busy");
        };
        var id = await test.JobAsync(new NotifyClient.Command("deaf", 1));
        await started.Task.WaitAsync(Ct);
        await using (var scope = test.Host.CreateScope()) {
            Assert.Equal(MessageChange.Requested, await scope.Get<IQueueStore>().CancelAsync(id, Ct));
            Assert.True(Assert.Single(await scope.Get<IQueueStore>().FindAsync([id], Ct)).CancelRequested);
        }

        goOn.SetResult();
        await test.EmptyAsync();
        Assert.Equal(state, await test.JobStateAsync(id));
        Assert.Single(test.Script.Calls);
    }

    [Fact]
    public async Task Spec0126_FR030_AMessageOfABatch_IsNotTriedAgain_AndTheOthersAre() {
        await using var test = await fixture.StartAsync(start: false);
        var asked = Guid.Empty;
        test.Script.Behavior = async call => {
            if (asked != Guid.Empty) return Result.Success();

            asked = call.Ids[0];
            await using var scope = test.Host.CreateScope();
            Assert.Equal(MessageChange.Requested, await scope.Get<IQueueStore>().CancelAsync(asked, Ct));
            Assert.False(call.Token.IsCancellationRequested);
            return AppError.RetryAfter(TimeSpan.Zero, "wait");
        };
        await test.SendBatchAsync("batch", 4);
        await test.StartWorkerAsync();
        await test.EmptyAsync();

        Assert.Equal(1, test.Script.Calls.Count(call => call.Ids.Contains(asked)));
        Assert.Equal(7, test.Script.Calls.Sum(static call => call.Numbers.Count));
    }

    [Fact]
    public async Task Spec0126_FR030_AMessageAskedToStop_WhoseWorkerDied_EndsAsCancelled() {
        await using var test = await fixture.StartAsync(start: false);
        var id = await test.JobAsync(new SettleInvoice.Command("lost", 1));
        await LoseAsync(test.Host, id, 1, true);

        await test.StartWorkerAsync();
        await test.EmptyAsync();
        Assert.Equal("cancelled", await test.JobStateAsync(id));
        Assert.Empty(test.Script.Calls);
    }

    [Theory]
    [InlineData(false, MessageOutcome.Dead)]
    [InlineData(true, MessageOutcome.WorkerLost)]
    public async Task Spec0126_FR024_ALayerThatKeepsNoDeadMessage_IsToldOfTheEnd_AndNothingStays(bool lost, MessageOutcome outcome) {
        var ends = new List<MessageEnd>();
        await using var test = await fixture.StartAsync(start: false, services: services => services.AddSingleton(new QueueHandlerDescriptor {
            Name = "layer.unkept",
            KeepDead = false,
            MaxAttempts = 2,
            OpenAsync = static (_, messages, _) => new ValueTask<object>(messages[0]),
            DispatchAsync = static (_, _, _) => new ValueTask<AppError?>(AppError.BusinessRule("no")),
            EndedAsync = (_, end, _) => {
                lock (ends) ends.Add(end);
                return ValueTask.CompletedTask;
            }
        }));
        var id = Guid.CreateVersion7();
        await using (var scope = test.Host.CreateScope())
            await scope.Get<IQueueStore>().EnqueueAsync(new StoredMessage { Id = id, Name = "layer.unkept", Body = "", Key = "k1" }, Ct);
        if (lost) await LoseAsync(test.Host, id, 3, false);

        await test.StartWorkerAsync();
        await test.EmptyAsync();
        var end = Assert.Single(ends);
        Assert.Equal((id, "k1", outcome), (end.Id, end.Key, end.Outcome));
    }

    // As if a node that is gone had run it.
    private static async Task LoseAsync(StoreTestHost host, Guid message, int attempt, bool asked) {
        await using var scope = host.CreateScope();
        var worker = Guid.CreateVersion7();
        await scope.Session.ExecuteAsync(
            $"INSERT INTO elarion_queue_workers (id, node, lease_until) VALUES ({worker}, {"gone"}, {DateTimeOffset.UtcNow.AddMinutes(-1)})", Ct);
        await scope.Session.ExecuteAsync(
            $"""
             UPDATE elarion_queue_messages SET state = 'running', attempt = {attempt}, losses = {attempt - 1}, worker_id = {worker}, cancel_requested = {asked}
             WHERE id = {message}
             """, Ct);
    }
}
