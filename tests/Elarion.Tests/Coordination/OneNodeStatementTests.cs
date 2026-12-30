using System.Data.Common;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Journals;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Journals;
using Elarion.Tests.Queues;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.Coordination;

/// <summary>
/// What a host with one queue and one journal asks PostgreSQL (ADR-0322). A turn of a worker stands for a second, so the numbers
/// do not depend on the speed of the machine.
/// </summary>
[Trait("Category", "Integration")]
public sealed class OneNodeStatementTests(JournalFixture fixture) : IClassFixture<JournalFixture> {
    // What goes by the clock and not by the turns may fall into any count: the search for what is over, the end of old parts.
    private const int ByTheClock = 12;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnIdleHost_AsksInEveryTurn_OnlyWithSeveralNodes(bool severalNodes) {
        await using var node = await StartAsync(severalNodes);
        var worker = node.Host.Services.GetRequiredService<QueueWorker>();
        var log = new StatementLog(node);
        var (ofQueue, ofJournal) = (worker.Turns, node.Worker.Turns);
        using (SqlCommandListeners.Add(log))
            await node.WaitAsync(() => Task.FromResult(worker.Turns >= ofQueue + 60 && node.Worker.Turns >= ofJournal + 60));

        if (severalNodes) Assert.InRange(log.Count, 110, int.MaxValue);
        else Assert.InRange(log.Count, 0, ByTheClock);
    }

    [Fact]
    public async Task ACommand_AMessage_AndAnEntry_CostWhatTheirWorkIs() {
        const int times = 30;
        await using var node = await StartAsync(false);
        var worker = node.Host.Services.GetRequiredService<QueueWorker>();
        var script = node.Host.Services.GetRequiredService<QueueScript>();
        // No turn from here on, only what they are told.
        // They are told once: a worker that is in a turn while the interval changes would take its next one in ten minutes.
        var (ofQueue, ofJournal) = (worker.Turns, node.Worker.Turns);
        node.Host.Services.GetRequiredService<IOptionsMonitor<QueuesOptions>>().CurrentValue.PollingInterval = TimeSpan.FromMinutes(10);
        node.Options.PollingInterval = TimeSpan.FromMinutes(10);
        node.Host.Services.GetRequiredService<QueueWakeUp>().Signal("");
        node.Host.Services.GetRequiredService<JournalWakeUp>().Signal("");
        await node.WaitAsync(() => Task.FromResult(worker.Turns > ofQueue && node.Worker.Turns > ofJournal));

        Assert.InRange(await CountAsync(async _ => {
            await using var scope = node.Host.CreateScope();
            await using var unit = await scope.Get<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Session.ExecuteAsync($"INSERT INTO store_demo_rows (id, tag) VALUES ({Guid.NewGuid().ToString("N")}, 'command')", Ct);
            await unit.CommitAsync(Ct);
        }), times, times + ByTheClock);
        Assert.InRange(await CountAsync(async number => {
            await using (var scope = node.Host.CreateScope())
                await scope.Get<IQueue<SingleMessage>>().EnqueueAsync(new SingleMessage("one", number), ct: Ct);
            await node.WaitAsync(() => Task.FromResult(script.Calls.Count > number));
        }), times, 5 * times + ByTheClock);
        Assert.InRange(await CountAsync(async number => {
            await node.AppendAsync(new OrderPaid("one", number));
            await node.WaitAsync(() => Task.FromResult(node.Got("order-paid", "one").Count > number));
        }), times, 8 * times + 2 * ByTheClock);

        async Task<int> CountAsync(Func<int, Task> act) {
            var log = new StatementLog(node);
            using (SqlCommandListeners.Add(log))
                for (var number = 0; number < times; number++) await act(number);
            return log.Count;
        }
    }

    // A host whose workers have looked around, and whose leases ask nothing of the database for the time of the test.
    private async Task<JournalNode> StartAsync(bool severalNodes) {
        var node = await fixture.StartAsync(start: false, services: services => {
            services.AddElarionNodeHints(options => options.SeveralNodes = severalNodes);
            services.AddSingleton<QueueScript>();
            QueueTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        });
        var queues = node.Host.Services.GetRequiredService<IOptionsMonitor<QueuesOptions>>().CurrentValue;
        (queues.LeaseDuration, node.Options.LeaseDuration) = (TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        await node.StartAsync();
        var worker = node.Host.Services.GetRequiredService<QueueWorker>();
        await node.WaitAsync(() => Task.FromResult(severalNodes ? worker.Turns > 20 && node.Worker.Turns > 20 : worker.Rests && node.Worker.Rests));
        (queues.LeaseDuration, node.Options.LeaseDuration) = (TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10));
        return node;
    }

    private sealed class StatementLog(JournalNode node) : ISqlCommandListener {
        private readonly string _connectionString = node.Host.Services.GetRequiredService<ISqlOwnStoreDatabase>().GetDataSource().ConnectionString;
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void OnCommand(DbCommand command) {
            if (command.Connection?.ConnectionString == _connectionString) Interlocked.Increment(ref _count);
        }
    }
}
