using System.Collections.Concurrent;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Queues;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Queues;

public sealed class QueueFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddSingleton<QueueScript>();
        QueueTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        MiniJobs.Add(services);
        services.AddElarionQueues(options => {
            options.PollingInterval = TimeSpan.FromMilliseconds(50);
            options.LeaseDuration = TimeSpan.FromSeconds(10);
            options.RetryDelay = static _ => TimeSpan.Zero;
        });
    }
}

/// <summary>The slice of the queue (ADR-0268) with generated handlers, real workers and a real PostgreSQL.</summary>
[Trait("Category", "Integration")]
public sealed class QueueSliceTests(QueueFixture fixture) : IClassFixture<QueueFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Sending ----------------------------------------------------------------------------------

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task AMessage_IsSentWithTheCallersTransaction_OrNotAtAll(StoreHost kind) {
        await using var test = await StartAsync(kind);

        foreach (var commit in new[] { false, true }) {
            await using var scope = test.Host.CreateScope();
            await using var unit = await scope.UnitOfWork.BeginAsync(default, Ct);
            await scope.Get<IQueue<SingleMessage>>().EnqueueAsync(new SingleMessage("sent", commit ? 1 : 0), Ct);
            if (commit) await unit.CommitAsync(Ct);
            else await unit.RollbackAsync(Ct);
        }

        await test.EmptyAsync();
        Assert.Equal([1], test.Numbers("sent"));
    }

    [Fact]
    public async Task AMessageOfAFormerName_ReachesTheHandler() {
        await using var test = await StartAsync();
        await using (var scope = test.Host.CreateScope())
            await scope.Get<IQueueStore>().EnqueueAsync(new StoredMessage {
                Id = Guid.CreateVersion7(), Name = "tests.single-before", Body = """{"Tag":"alias","Number":4}"""
            }, Ct);

        await test.EmptyAsync();
        Assert.Equal([4], test.Numbers("alias"));
    }

    // ---- Ending -----------------------------------------------------------------------------------

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task ABatch_RunsInOneTransaction_WhichEndsItsMessages(StoreHost kind) {
        await using var test = await StartAsync(kind, start: false);
        var transactions = new ConcurrentBag<string?>();
        var openInside = new ConcurrentBag<long>();
        test.Script.Behavior = async call => {
            var session = call.Services.GetRequiredService<ISqlSession>();
            transactions.Add(await session.QueryValueAsync<string>($"SELECT pg_current_xact_id()::text", call.Token));
            await WriteAsync(call);
            openInside.Add(await test.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_queue_messages"));
            return Result.Success();
        };
        await test.SendBatchAsync("one", 40);
        await test.StartWorkerAsync();
        await test.EmptyAsync();

        var call = Assert.Single(test.Script.Calls);
        Assert.Equal(Enumerable.Range(0, 40), call.Numbers);
        Assert.Equal(40, call.Ids.Distinct().Count());
        Assert.Single(transactions);
        Assert.Equal([40L], openInside);
        Assert.Equal(40, await test.Host.CountBusinessRowsAsync("one"));
    }

    [Fact]
    public async Task ABatchWithABadMessage_IsHalvedUntilTheBadOneStandsAlone() {
        await using var test = await StartAsync(start: false);
        test.Script.Behavior = async call => {
            await WriteAsync(call);
            return call.Numbers.Contains(37) ? AppError.BusinessRule("37 is bad") : Result.Success();
        };
        await test.SendBatchAsync("halved", 64);
        await test.StartWorkerAsync();
        await test.WaitAsync(async () => await test.CountAsync("waiting", "running") == 0);

        Assert.Equal(63, await test.Host.CountBusinessRowsAsync("halved"));
        Assert.Equal(1, await test.CountAsync("dead"));
        // 64, then two halves at each of the six levels below it.
        Assert.Equal(13, test.Script.Calls.Count);
        Assert.Contains("37 is bad", await test.Host.ScalarAsync<string>("SELECT error FROM elarion_queue_messages"));
    }

    [Fact]
    public async Task AMessageTheHandlerFailedAlone_IsDead_AndTheOthersAreDone() {
        await using var test = await StartAsync(start: false);
        test.Script.Behavior = async call => {
            await WriteAsync(call);
            call.Fail!(3, AppError.Validation("no address"));
            return Result.Success();
        };
        await test.SendBatchAsync("named", 10);
        await test.StartWorkerAsync();
        await test.WaitAsync(async () => await test.CountAsync("waiting", "running") == 0);

        Assert.Single(test.Script.Calls);
        Assert.Equal(1, await test.CountAsync("dead"));
        Assert.Equal(10, await test.Host.CountBusinessRowsAsync("named"));
    }

    [Fact]
    public async Task ARepeatedTransaction_EndsTheMessagesOnce_AndForgetsWhatTheFirstRunFailed() {
        await using var test = await StartAsync(start: false);
        test.Script.Behavior = async call => {
            await WriteAsync(call);
            if (test.Script.Calls.Count > 1) return Result.Success();

            call.Fail!(0, AppError.Validation("said by the run that was rolled back"));
            await call.Services.GetRequiredService<ISqlSession>().ExecuteAsync(
                $"DO $$ BEGIN RAISE EXCEPTION 'serialization' USING ERRCODE = '40001'; END $$", call.Token);
            return Result.Success();
        };
        await test.SendBatchAsync("repeated", 10);
        await test.StartWorkerAsync();
        await test.EmptyAsync();

        Assert.Equal([10, 10], test.Script.Calls.Select(static call => call.Numbers.Count));
        Assert.Same(test.Script.Calls[0].Services, test.Script.Calls[1].Services);
        Assert.Equal(10, await test.Host.CountBusinessRowsAsync("repeated"));
    }

    [Fact]
    public async Task WhenEverythingFails_TheRestOfABatchWaits_WithItsAttemptsKept() {
        await using var test = await StartAsync(start: false, configure: options => options.RetryDelay = static _ => TimeSpan.FromHours(1));
        test.Script.Behavior = static _ => throw new TimeoutException("the other system is down");
        await test.SendBatchAsync("down", 64);
        await test.StartWorkerAsync();
        await test.WaitAsync(async () =>
            await test.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_queue_messages WHERE state = 'waiting' AND due_on_utc > now()") == 64);

        Assert.InRange(test.Script.Calls.Count, 7, 12);
        Assert.Equal(QueueWorker.LoneFailuresBeforeWaiting,
            await test.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_queue_messages WHERE attempt = 1"));
    }

    [Fact]
    public async Task AHandlerWithoutATransaction_EndsItsMessageAfterwards() {
        await using var test = await StartAsync();
        await using (var scope = test.Host.CreateScope())
            await scope.Get<IQueue<OutsideMessage>>().EnqueueAsync(new OutsideMessage("outside", 1), Ct);

        await test.EmptyAsync();
        Assert.Equal([1], test.Numbers("outside"));
    }

    // ---- Attempts ---------------------------------------------------------------------------------

    [Fact]
    public async Task AFailingMessage_KeepsItsIdOverItsAttempts_IsDead_AndRunsAgainWhenAsked() {
        await using var test = await StartAsync();
        test.Script.Behavior = static _ => throw new InvalidOperationException("broken");
        Guid id;
        await using (var scope = test.Host.CreateScope())
            id = await scope.Get<IQueue<SingleMessage>>().EnqueueAsync(new SingleMessage("dies", 1), Ct);
        await test.WaitAsync(async () => await test.CountAsync("dead") == 1);

        Assert.Equal([1, 2, 3], test.Script.Calls.Select(static call => call.Attempt));
        Assert.All(test.Script.Calls, call => Assert.Equal([id], call.Ids));

        test.Script.Behavior = static _ => Task.FromResult(Result.Success());
        await using (var scope = test.Host.CreateScope())
            Assert.Equal(MessageChange.Made, await scope.Get<IQueueStore>().RetryAsync(id, Ct));
        await test.EmptyAsync();
        Assert.Equal(1, test.Script.Calls[^1].Attempt);
    }

    [Fact]
    public async Task RetryAfter_UsesNoAttempt() {
        await using var test = await StartAsync();
        test.Script.Behavior = call => Task.FromResult<Result>(
            test.Script.Calls.Count <= 5 ? JobError.RetryAfter(TimeSpan.FromMilliseconds(10)) : Result.Success());
        await using (var scope = test.Host.CreateScope())
            await scope.Get<IQueue<SingleMessage>>().EnqueueAsync(new SingleMessage("later", 1), Ct);

        await test.EmptyAsync();
        Assert.Equal(6, test.Script.Calls.Count);
        Assert.All(test.Script.Calls, static call => Assert.Equal(1, call.Attempt));
    }

    // ---- Lost workers -----------------------------------------------------------------------------

    [Fact]
    public async Task ARunThatLostItsMessages_WritesNothing_AndTheOtherNodeRunsThemOneByOne() {
        await using var test = await StartAsync(start: false);
        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Script.Behavior = async call => {
            started.TrySetResult();
            await hanging.Task.WaitAsync(TimeSpan.FromSeconds(40));
            await WriteAsync(call, "old");
            return Result.Success();
        };
        await test.SendBatchAsync("lost", 5);
        await test.StartWorkerAsync();
        await started.Task.WaitAsync(Ct);

        await using var peer = fixture.CreatePeer(test.Host);
        var peerScript = peer.Services.GetRequiredService<QueueScript>();
        peerScript.Behavior = async call => {
            await WriteAsync(call, "new");
            return Result.Success();
        };
        await test.Host.ScalarAsync<int>("UPDATE elarion_queue_workers SET lease_until = now() - interval '1 second' RETURNING 1");
        var other = peer.Services.GetRequiredService<QueueWorker>();
        await other.StartAsync(Ct);
        await other.TakeOverAsync();
        await test.EmptyAsync();
        hanging.SetResult();
        await test.StopWorkerAsync();
        await other.StopAsync(Ct);

        Assert.Equal(0, await test.Host.CountBusinessRowsAsync("old"));
        Assert.Equal(5, await test.Host.CountBusinessRowsAsync("new"));
        Assert.Equal(5, peerScript.Calls.Count);
        Assert.All(peerScript.Calls, static call => Assert.Single(call.Numbers));
    }

    [Fact]
    public async Task AMessageThatDiedWithThreeWorkers_IsDead_ThoughItHasAttemptsLeft() {
        await using var test = await StartAsync(start: false);
        await using (var scope = test.Host.CreateScope())
            await scope.Get<IQueue<OutsideMessage>>().EnqueueAsync(new OutsideMessage("kills", 1), Ct);
        foreach (var state in new[] { "waiting", "waiting", "dead" }) {
            await test.Host.ScalarAsync<int>(
                """
                WITH w AS (INSERT INTO elarion_queue_workers VALUES (gen_random_uuid(), 'gone', now() - interval '1 second') RETURNING id)
                UPDATE elarion_queue_messages SET state = 'running', attempt = attempt + 1, worker_id = (SELECT id FROM w) RETURNING 1
                """);
            await test.Host.Services.GetRequiredService<QueueWorker>().TakeOverAsync();
            Assert.Equal(1, await test.CountAsync(state));
        }
    }

    [Fact]
    public async Task ANodeThatWasTakenOver_ClaimsNothing_UntilItRegistersAnew() {
        await using var test = await StartAsync();
        await test.WaitAsync(async () => await test.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_queue_workers") == 1);
        await test.Host.ScalarAsync<int>("UPDATE elarion_queue_workers SET lease_until = now() - interval '1 second' RETURNING 1");
        await using var peer = fixture.CreatePeer(test.Host);
        await peer.Services.GetRequiredService<QueueWorker>().TakeOverAsync();
        await test.SendBatchAsync("anew", 5);
        await test.EmptyAsync();

        Assert.Equal(5, test.Numbers("anew").Count());
        Assert.Equal(1, await test.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_queue_workers"));
        Assert.All(test.Script.Calls, static call => Assert.Equal(1, call.Attempt));
    }

    [Fact]
    public async Task AStoppingNode_GivesItsMessagesBack_WithTheirAttempts() {
        await using var test = await StartAsync(start: false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Script.Behavior = async call => {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, call.Token);
            return Result.Success();
        };
        await test.SendBatchAsync("stopped", 5);
        await test.StartWorkerAsync();
        await started.Task.WaitAsync(Ct);
        await test.StopWorkerAsync();

        Assert.Equal(5, await test.Host.ScalarAsync<long>(
            "SELECT count(*) FROM elarion_queue_messages WHERE state = 'waiting' AND attempt = 0 AND losses = 0"));
        Assert.Equal(0, await test.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_queue_workers"));
    }

    // ---- A job on top -----------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AJob_KeepsItsRecord_WhenItsMessageIsGone(bool transactional) {
        await using var test = await StartAsync();
        var id = await test.JobAsync(transactional ? new SettleInvoice.Command("job", 7) : new NotifyClient.Command("job", 7));
        await test.EmptyAsync();

        Assert.Equal([id], Assert.Single(test.Script.Calls).Ids);
        Assert.Equal("succeeded", await test.JobStateAsync(id));
    }

    [Fact]
    public async Task AJob_FailsWithItsReason_AndIsRetried() {
        await using var test = await StartAsync();
        test.Script.Behavior = async call => {
            await WriteAsync(call);
            return AppError.BusinessRule("no money");
        };
        var id = await test.JobAsync(new SettleInvoice.Command("fails", 1));
        await test.WaitAsync(async () => await test.JobStateAsync(id) == "failed");
        Assert.Equal(0, await test.Host.CountBusinessRowsAsync("fails"));
        Assert.Contains("no money", await test.Host.ScalarAsync<string>("SELECT error FROM mini_jobs"));

        test.Script.Behavior = static _ => Task.FromResult(Result.Success());
        await using (var scope = test.Host.CreateScope())
            Assert.Equal(MessageChange.Made, await scope.Get<MiniJobs>().RetryAsync(id, Ct));
        await test.WaitAsync(async () => await test.JobStateAsync(id) == "succeeded");
    }

    [Fact]
    public async Task AMessageWhoseEndCouldNotBeWritten_IsNotStuck_WhileItsNodeLives() {
        await using var test = await StartAsync();
        var id = await test.JobAsync(new SettleInvoice.Command("unwritten", 1), DateTimeOffset.UtcNow.AddHours(1));
        test.Script.Behavior = static _ => Task.FromResult<Result>(AppError.BusinessRule("no money"));
        await using (var scope = test.Host.CreateScope()) {
            // The layer cannot write the end of its job.
            await scope.Session.ExecuteAsync($"ALTER TABLE mini_jobs RENAME TO mini_jobs_gone", Ct);
            await scope.Get<IQueueStore>().MoveAsync(id, DateTimeOffset.UtcNow, Ct);
        }

        await test.WaitAsync(() => Task.FromResult(test.Script.Calls.Count >= 2));
        await using (var scope = test.Host.CreateScope())
            await scope.Session.ExecuteAsync($"ALTER TABLE mini_jobs_gone RENAME TO mini_jobs", Ct);
        await test.WaitAsync(async () => await test.JobStateAsync(id) == "failed");
    }

    [Fact]
    public async Task AWaitingJob_IsCancelled_InItsRecordToo() {
        await using var test = await StartAsync();
        var id = await test.JobAsync(new SettleInvoice.Command("cancelled", 1), DateTimeOffset.UtcNow.AddHours(1));
        Assert.Equal("waiting", await test.JobStateAsync(id));
        await using (var scope = test.Host.CreateScope())
            Assert.Equal(MessageChange.Made, await scope.Get<MiniJobs>().CancelAsync(id, Ct));

        Assert.Equal("cancelled", await test.JobStateAsync(id));
        Assert.Equal(0, await test.CountAsync("waiting", "running", "dead"));
    }

    [Fact]
    public async Task AJobWhoseLastAttemptDiedWithItsNode_HasFailedInItsRecord() {
        await using var test = await StartAsync(start: false);
        var id = await test.JobAsync(new SettleInvoice.Command("gone", 1));
        await test.Host.ScalarAsync<int>(
            """
            WITH w AS (INSERT INTO elarion_queue_workers VALUES (gen_random_uuid(), 'gone', now() - interval '1 second') RETURNING id)
            UPDATE elarion_queue_messages SET state = 'running', attempt = 3, worker_id = (SELECT id FROM w) RETURNING 1
            """);
        await test.Host.Services.GetRequiredService<QueueWorker>().TakeOverAsync();

        Assert.Equal("failed", await test.JobStateAsync(id));
        Assert.Contains("worker.lost", await test.Host.ScalarAsync<string>("SELECT error FROM mini_jobs"));
    }

    // ---- The host of a test -----------------------------------------------------------------------

    private static async Task WriteAsync(QueueCall call, string? tag = null) {
        var session = call.Services.GetRequiredService<ISqlSession>();
        foreach (var _ in call.Numbers)
            await session.ExecuteAsync(
                $"INSERT INTO store_demo_rows (id, tag) VALUES ({Guid.NewGuid().ToString("N")}, {tag ?? call.Tag})", CancellationToken.None);
    }

    private async Task<Running> StartAsync(StoreHost kind = StoreHost.Sql, bool start = true, Action<QueuesOptions>? configure = null) {
        var host = await fixture.CreateHostAsync(kind);
        configure?.Invoke(host.Services.GetRequiredService<QueuesOptions>());
        await using (var scope = host.CreateScope()) await scope.Session.ExecuteAsync(SqlStatement.Verbatim(MiniJobs.CreateTable), Ct);
        var running = new Running(host);
        if (start) await running.StartWorkerAsync();
        return running;
    }

    private sealed class Running(StoreTestHost host) : IAsyncDisposable {
        private bool _started;

        public StoreTestHost Host => host;
        public QueueScript Script => host.Services.GetRequiredService<QueueScript>();
        private QueueWorker Worker => host.Services.GetRequiredService<QueueWorker>();

        public async Task StartWorkerAsync() {
            await Worker.StartAsync(Ct);
            _started = true;
        }

        public async Task StopWorkerAsync() {
            if (_started) await Worker.StopAsync(CancellationToken.None);
            _started = false;
        }

        public IEnumerable<int> Numbers(string tag) {
            return Script.Calls.Where(call => call.Tag == tag).SelectMany(static call => call.Numbers);
        }

        public async Task SendBatchAsync(string tag, int count) {
            await using var scope = host.CreateScope();
            await scope.Get<IQueue<BatchMessage>>().EnqueueManyAsync(
                [.. Enumerable.Range(0, count).Select(number => new BatchMessage(tag, number))], Ct);
        }

        public async Task<Guid> JobAsync(object command, DateTimeOffset? dueAt = null) {
            await using var scope = host.CreateScope();
            return await scope.Get<MiniJobs>().EnqueueAsync(command, dueAt, Ct);
        }

        public async Task<string?> JobStateAsync(Guid id) {
            await using var scope = host.CreateScope();
            return await scope.Get<MiniJobs>().StateAsync(id, Ct);
        }

        public Task<long> CountAsync(params string[] states) {
            return host.ScalarAsync<long>("SELECT count(*) FROM elarion_queue_messages WHERE state = ANY($1)", (object)states);
        }

        public Task EmptyAsync() {
            return WaitAsync(async () => await CountAsync("waiting", "running", "dead") == 0);
        }

        public async Task WaitAsync(Func<Task<bool>> condition) {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            while (!await condition()) await Task.Delay(20, limit.Token);
        }

        public async ValueTask DisposeAsync() {
            await StopWorkerAsync();
            await host.DisposeAsync();
        }
    }
}
