using Elarion.Abstractions;
using Elarion.Abstractions.Queues;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.Queues;

/// <summary>What happens about a message that is dead (spec 0126, FR-023), and about what keeps the table from being cleaned.</summary>
[Trait("Category", "Integration")]
public sealed class QueueDeadMessageTests(QueueFixture fixture) : IClassFixture<QueueFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0126_FR023_TheHandlerOfDeadMessages_GetsEachDeathOnce_AsAMessageOfItsOwn() {
        await using var test = await fixture.StartAsync();
        var refused = 0;
        test.Script.Behavior = async call => {
            if (call.Consumer == "fragile") return AppError.BusinessRule("no paper");
            await QueueTestHost.WriteAsync(call, "marked");
            // It is retried as any message, with its writes undone.
            return Interlocked.Increment(ref refused) == 1 ? throw new TimeoutException("once") : Result.Success();
        };
        var sent = await test.SendAsync(new FragileMessage("a", 7));
        await test.WaitAsync(async () => await test.CountAsync("dead") == 1 && await test.CountAsync("waiting", "running") == 0);

        var failed = test.Script.Calls.Where(static call => call.Consumer == "failed").ToList();
        Assert.Equal([1, 2], failed.Select(static call => call.Attempt));
        Assert.All(failed, call => Assert.Equal((sent.Id, 7), (call.Ids[0], call.Numbers[0])));
        Assert.Matches(@"^a\|1\|.*no paper", failed[0].Tag);
        Assert.Equal(1, await test.Host.CountBusinessRowsAsync("marked"));

        // Sent again it dies again, which is another death.
        await using (var scope = test.Host.CreateScope()) await scope.Get<IQueueStore>().RetryAsync(sent.Id, Ct);
        await test.WaitAsync(async () => await test.Host.CountBusinessRowsAsync("marked") == 2);
        Assert.Equal(1, await test.CountAsync("dead"));
    }

    [Fact]
    public async Task Spec0126_FR023_AMessageThatDiesWithItsWorker_ReachesItsHandlerToo() {
        await using var test = await fixture.StartAsync(start: false);
        var sent = await test.SendAsync(new FragileMessage("lost", 1));
        for (var worker = 0; worker < 2; worker++) {
            await test.Host.ScalarAsync<int>(
                """
                WITH w AS (INSERT INTO elarion_queue_workers VALUES (gen_random_uuid(), 'gone', now() - interval '1 second') RETURNING id)
                UPDATE elarion_queue_messages SET state = 'running', attempt = attempt + 1, losses = 2, worker_id = (SELECT id FROM w) RETURNING 1
                """);
            await test.Host.Services.GetRequiredService<QueueWorker>().TakeOverAsync();
        }

        await test.StartWorkerAsync();
        await test.WaitAsync(async () => await test.CountAsync("waiting", "running") == 0);
        var call = Assert.Single(test.Script.Calls);
        Assert.Equal(("failed", sent.Id), (call.Consumer, call.Ids[0]));
        Assert.Contains("lost|2|The process that ran the message died", call.Tag);
    }

    [Fact]
    public async Task Spec0126_FR023_ACancelledMessage_IsNoDeadOne() {
        await using var test = await fixture.StartAsync(start: false);
        var sent = await test.SendAsync(new FragileMessage("gone", 1));
        await using (var scope = test.Host.CreateScope()) Assert.Equal(MessageChange.Made, await scope.Get<IQueueStore>().CancelAsync(sent.Id, Ct));
        Assert.Equal(0, await test.CountAsync("waiting", "dead"));
    }

    // The operator's scenario of the spec: the log names the session that keeps the table from being cleaned.
    [Fact]
    public async Task ATransactionThatStaysOpen_IsLoggedOnce_WithItsSession() {
        await using var test = await fixture.StartAsync(start: false);
        var logs = new JobLogs();
        var store = await StoreWorkerAsync(test, logs);
        await store.WarnOfOldTransactionAsync(TimeSpan.Zero);
        Assert.Empty(logs.Entries);

        await using var scope = test.Host.CreateScope();
        await using var open = await scope.Get<ISqlDatabase>().BeginTransactionAsync(Ct);
        await open.ExecuteAsync($"INSERT INTO store_demo_rows (id, tag) VALUES ('open', 'open')", Ct);
        var pid = await open.QueryValueAsync<int>($"SELECT pg_backend_pid()", Ct);
        await store.WarnOfOldTransactionAsync(TimeSpan.FromMinutes(5));
        Assert.Empty(logs.Entries);
        await store.WarnOfOldTransactionAsync(TimeSpan.Zero);
        await store.WarnOfOldTransactionAsync(TimeSpan.Zero);
        var (level, _, message) = Assert.Single(logs.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains($"session {pid} ", message);
    }

    [Fact]
    public async Task Spec0126_FR004_OverdueMessagesNobodyHandles_AreLoggedOnce_ByName() {
        await using var test = await fixture.StartAsync(start: false);
        var logs = new JobLogs();
        var store = await StoreWorkerAsync(test, logs);
        var hourAgo = DateTimeOffset.UtcNow.AddHours(-1);
        await using (var scope = test.Host.CreateScope()) {
            foreach (var (name, due) in new[] { ("gone.old", hourAgo), ("gone.new", DateTimeOffset.UtcNow), ("gone.paused", hourAgo), ("tests.fragile-before", hourAgo) })
                await scope.Get<IQueueStore>().EnqueueAsync(new StoredMessage { Id = Guid.CreateVersion7(), Name = name, DueAt = due, Body = "{}" }, Ct);
            await scope.Get<IQueueControl>().PauseAsync("gone.paused", ct: Ct);
        }

        await store.WarnOfUnconsumedAsync(TimeSpan.FromMinutes(10));
        await store.WarnOfUnconsumedAsync(TimeSpan.FromMinutes(10));

        var (level, _, message) = Assert.Single(logs.Entries);
        Assert.Equal(LogLevel.Warning, level);
        Assert.Contains("untouched: gone.old. ", message);
    }

    private static async Task<QueueStoreWorker> StoreWorkerAsync(QueueTestHost test, JobLogs logs) {
        var services = test.Host.Services;
        await using var scope = test.Host.CreateScope();
        var dialect = await services.GetRequiredService<QueueDatabase>().DialectAsync(scope.Session, Ct);
        return new QueueStoreWorker("", services.GetRequiredService<IServiceScopeFactory>(), dialect, QueueTables.Default,
            services.GetRequiredService<QueueCatalog>(), services.GetRequiredService<IOptionsMonitor<QueuesOptions>>(), TimeProvider.System,
            services.GetRequiredService<QueueHints>(), logs.CreateLogger("queues"), []);
    }
}
