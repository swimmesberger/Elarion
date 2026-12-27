using System.Collections.Concurrent;
using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Queues;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.Queues;

/// <summary>What keeps a due message from starting, and what starts first (spec 0126, FR-019 to FR-021), on PostgreSQL.</summary>
[Trait("Category", "Integration")]
public sealed class QueueLimitTests(QueueFixture fixture) : IClassFixture<QueueFixture> {
    private const string First = "limits.first";
    private const string Second = "limits.second";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Runs until the test lets it, and knows how many run beside each other.
    private sealed class Gauge {
        private readonly SemaphoreSlim _open = new(0);
        private int _running;
        private int _most;

        public int Running => Volatile.Read(ref _running);
        public int Most => Volatile.Read(ref _most);

        public async Task<Result> RunAsync(QueueCall call) {
            var running = Interlocked.Increment(ref _running);
            int most;
            while ((most = Volatile.Read(ref _most)) < running && Interlocked.CompareExchange(ref _most, running, most) != most) { }

            await _open.WaitAsync(call.Token);
            Interlocked.Decrement(ref _running);
            return Result.Success();
        }

        public void Open(int calls) {
            _open.Release(calls);
        }
    }

    private async Task SendAsync(QueueTestHost test, int first, int second = 0) {
        for (var number = 0; number < first; number++) await test.SendAsync(new FirstMessage("f", number));
        for (var number = 0; number < second; number++) await test.SendAsync(new SecondMessage("s", number));
    }

    // ---- Limits -----------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0126_FR019_ALimitPerNode_HoldsForTheQueue_AndTheOthersGoOn() {
        await using var test = await fixture.StartAsync(start: false, configure: static options => options.ByName[First] = new QueueOptions { PerNode = 2 });
        var gauge = new Gauge();
        test.Script.Behavior = call => call.Consumer == "first" ? gauge.RunAsync(call) : Task.FromResult(Result.Success());
        await SendAsync(test, 6, 6);
        await test.StartWorkerAsync();
        await test.WaitAsync(async () => await test.CountAsync("waiting") == 4 && gauge.Running == 2 && await test.CountAsync("running") == 2);

        gauge.Open(6);
        await test.EmptyAsync();
        Assert.Equal(2, gauge.Most);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0126_FR019_ALimitAcrossNodes_CountsTheCallsOfAllNodes(bool batches) {
        var queue = batches ? "limits.batch" : First;
        await using var test = await fixture.StartAsync(start: false);
        await using var peer = fixture.CreatePeer(test.Host);
        var gauge = new Gauge();
        foreach (var services in new[] { test.Host.Services, peer.Services }) {
            services.GetRequiredService<IOptionsMonitor<QueuesOptions>>().CurrentValue.ByName[queue] = new QueueOptions { AcrossNodes = 3 };
            services.GetRequiredService<QueueScript>().Behavior = gauge.RunAsync;
        }

        if (batches)
            for (var number = 0; number < 40; number++) await test.SendAsync(new LimitedBatchMessage("b", number));
        else await SendAsync(test, 20);
        var other = peer.Services.GetRequiredService<QueueWorker>();
        await Task.WhenAll(test.StartWorkerAsync(), other.StartAsync(Ct));
        await test.WaitAsync(() => Task.FromResult(gauge.Running == 3));
        // Several polls of both nodes find nothing they may start.
        await Task.Delay(300, Ct);
        Assert.Equal(3, gauge.Running);

        gauge.Open(40);
        await test.EmptyAsync();
        await other.StopAsync(Ct);
        Assert.Equal(3, gauge.Most);
    }

    [Fact]
    public async Task Spec0126_FR019_AFullQueueOfLongWork_LeavesTheOwnPlacesOfAnother() {
        await using var test = await fixture.StartAsync(start: false, configure: static options => options.MaxConcurrency = 1);
        await using var peer = fixture.CreatePeer(test.Host, static services => {
            foreach (var descriptor in services.Where(static d => d.ImplementationInstance is QueueHandlerDescriptor { Name: Second }).ToArray()) {
                services.Remove(descriptor);
                services.AddSingleton((QueueHandlerDescriptor)descriptor.ImplementationInstance! with { OwnPlaces = 2 });
            }
        });
        peer.Services.GetRequiredService<IOptionsMonitor<QueuesOptions>>().CurrentValue.MaxConcurrency = 1;
        var gauge = new Gauge();
        var script = peer.Services.GetRequiredService<QueueScript>();
        script.Behavior = call => call.Consumer == "first" ? gauge.RunAsync(call) : Task.FromResult(Result.Success());
        var worker = peer.Services.GetRequiredService<QueueWorker>();
        await worker.StartAsync(Ct);
        await SendAsync(test, 2);
        await test.WaitAsync(() => Task.FromResult(gauge.Running == 1));
        await SendAsync(test, 0, 3);
        await test.WaitAsync(() => Task.FromResult(script.Calls.Count(static call => call.Consumer == "second") == 3));
        Assert.Equal(1, gauge.Running);
        gauge.Open(2);
        await worker.StopAsync(Ct);
    }

    // ---- Pause and hold ---------------------------------------------------------------------------

    [Fact]
    public async Task Spec0126_FR019_APausedQueue_StartsNothing_UntilItIsResumed_AndTheOthersGoOn() {
        await using var test = await fixture.StartAsync();
        await using (var scope = test.Host.CreateScope()) await scope.Get<IQueueControl>().PauseAsync(First, "the printer burns", Ct);
        await SendAsync(test, 2, 2);
        await test.WaitAsync(() => Task.FromResult(test.Numbers("s").Count() == 2));
        await using (var scope = test.Host.CreateScope()) {
            var control = scope.Get<IQueueControl>();
            var queues = await control.ListAsync(Ct);
            var paused = queues.Single(static queue => queue.Queue == First);
            Assert.Equal((2, "the printer burns"), (paused.Waiting, paused.PauseNote));
            Assert.NotNull(paused.PausedAt);
            Assert.NotNull(paused.OldestDueAt);
            Assert.Null(queues.Single(static queue => queue.Queue == Second).PausedAt);
            Assert.Empty(test.Numbers("f"));

            Assert.True(await control.ResumeAsync(First, Ct));
            Assert.False(await control.ResumeAsync(First, Ct));
        }

        await test.EmptyAsync();
        Assert.Equal(2, test.Numbers("f").Count());
    }

    [Fact]
    public async Task Spec0126_FR019_ABusySystem_HoldsTheWholeQueue_WhenItsHandlerSaysSo() {
        await using var test = await fixture.StartAsync(start: false, configure: static options => options.ByName[First] = new QueueOptions { PerNode = 1 });
        test.Script.Behavior = static _ => Task.FromResult<Result>(AppError.RetryAfter(TimeSpan.FromHours(1), "Too many requests.", holdQueue: true));
        await SendAsync(test, 3);
        await test.StartWorkerAsync();
        await using var scope = test.Host.CreateScope();
        // A call is noted when its handler starts; the hold is written when it has ended.
        await test.WaitAsync(async () => (await scope.Get<IQueueControl>().ListAsync(Ct)).Any(static queue => queue is { Queue: First, HeldUntil: not null }));
        // Several polls find nothing they may start.
        await Task.Delay(300, Ct);
        var held = (await scope.Get<IQueueControl>().ListAsync(Ct)).Single(static queue => queue.Queue == First);

        // A second one may have been claimed between the end of the first and nothing else: the hold is in its transaction.
        Assert.Single(test.Script.Calls);
        Assert.Equal((3, "Too many requests."), (held.Waiting, held.HoldReason));
        Assert.True(held.HeldUntil > DateTimeOffset.UtcNow.AddMinutes(50));
        await scope.Get<IQueueControl>().HoldAsync(First, DateTimeOffset.UtcNow.AddMinutes(1), ct: Ct);
        Assert.Equal(held.HeldUntil, (await scope.Get<IQueueControl>().ListAsync(Ct)).Single(static queue => queue.Queue == First).HeldUntil);
    }

    [Fact]
    public async Task Spec0126_FR022_TheDeadMessages_AreListedWithTheirError_AndWhatWaitsBehindThem() {
        await using var test = await fixture.StartAsync();
        test.Script.Behavior = static call => Task.FromResult<Result>(call.Numbers[0] == 1 ? AppError.BusinessRule("no paper") : Result.Success());
        var dead = await test.SendAsync(new OrderedMessage("dead", 1));
        await test.SendAsync(new OrderedMessage("dead", 2));
        await test.SendAsync(new OrderedMessage("dead", 3));
        await test.WaitAsync(async () => await test.CountAsync("dead") == 1);
        await using var scope = test.Host.CreateScope();
        var control = scope.Get<IQueueControl>();

        var message = Assert.Single(await control.ListDeadAsync("tests.ordered", ct: Ct));
        Assert.Equal((dead.Id, "tests.ordered:dead", 1), (message.Message.Id, message.Message.Key, message.Message.Attempts));
        Assert.Contains("no paper", message.Message.Error?.Message);
        Assert.Contains("\"number\":1", message.Body);
        Assert.Empty(await control.ListDeadAsync("tests.ordered", after: dead.Id, ct: Ct));
        var queue = (await control.ListAsync(Ct)).Single(static queue => queue.Queue == "tests.ordered");
        Assert.Equal((1, 2, 2), (queue.Dead, queue.Blocked, queue.BehindDead));
    }

    // ---- What starts first ------------------------------------------------------------------------

    [Fact]
    public async Task Spec0126_FR019_AHigherPriority_IsServedFirst() {
        await using var test = await fixture.StartAsync(start: false, configure: static options => {
            options.MaxConcurrency = 1;
            options.ByName[Second] = new QueueOptions { Priority = 1 };
        });
        await SendAsync(test, 4, 4);
        await test.StartWorkerAsync();
        await test.EmptyAsync();
        Assert.Equal("ssssffff", string.Concat(test.Script.Calls.Select(static call => call.Tag)));
    }

    [Fact]
    public async Task Spec0126_FR019_QueuesOfOnePriority_ShareTheStartsByWeight() {
        await using var test = await fixture.StartAsync(start: false, configure: static options => {
            options.MaxConcurrency = 1;
            options.ByName[Second] = new QueueOptions { Weight = 3 };
        });
        await SendAsync(test, 8, 8);
        await test.StartWorkerAsync();
        await test.EmptyAsync();
        var starts = string.Concat(test.Script.Calls.Select(static call => call.Tag));
        Assert.Equal(6, starts[..8].Count(static tag => tag == 's'));
    }

    // ---- Role, trace, wake-up ---------------------------------------------------------------------

    [Fact]
    public async Task Spec0126_FR019_AMessageForARole_IsHandledByItsHolderAlone_AndKeepsNoOtherBack() {
        await using var test = await fixture.StartAsync();
        var lease = new MutableRoleLease { Role = "printer" };
        await using var peer = fixture.CreatePeer(test.Host,
            services => services.AddSingleton<IRoleLeaseRegistry>(new FakeRoleLeaseRegistry(lease)));
        var script = peer.Services.GetRequiredService<QueueScript>();
        var worker = peer.Services.GetRequiredService<QueueWorker>();
        await worker.StartAsync(Ct);
        await using (var scope = test.Host.CreateScope())
            await scope.Get<IQueue<FirstMessage>>().EnqueueAsync(new FirstMessage("role", 1), new EnqueueOptions { Role = "printer" }, Ct);
        await SendAsync(test, 1);
        await test.WaitAsync(async () => await test.CountAsync("waiting", "running") == 1);
        Assert.DoesNotContain("role", test.Script.Calls.Concat(script.Calls).Select(static call => call.Tag));

        lease.IsHeld = true;
        await test.EmptyAsync();
        Assert.Contains("role", script.Calls.Select(static call => call.Tag));
        await worker.StopAsync(Ct);
    }

    [Fact]
    public async Task Spec0126_FR020_AMessage_RunsUnderTheTraceItWasSentIn() {
        await using var test = await fixture.StartAsync();
        var traces = new ConcurrentBag<string?>();
        test.Script.Behavior = _ => {
            traces.Add(Activity.Current?.TraceId.ToString());
            return Task.FromResult(Result.Success());
        };
        using var activity = new Activity("a request").SetIdFormat(ActivityIdFormat.W3C).Start();
        await SendAsync(test, 1);
        await test.EmptyAsync();
        Assert.Equal([activity.TraceId.ToString()], traces);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0126_FR021_ADueMessage_StartsWithoutAPoll_OnItsNodeAndOnAnother(bool onAnother) {
        await using var test = await fixture.StartAsync(start: false, configure: static options => options.PollingInterval = TimeSpan.FromMinutes(5));
        await using var peer = fixture.CreatePeer(test.Host);
        peer.Services.GetRequiredService<IOptionsMonitor<QueuesOptions>>().CurrentValue.PollingInterval = TimeSpan.FromMinutes(5);
        var node = onAnother ? peer.Services : test.Host.Services;
        var worker = node.GetRequiredService<QueueWorker>();
        await worker.StartAsync(Ct);
        // The first message may still be found by the look at the start; the later ones are not.
        for (var number = 1; number <= 3; number++) {
            await SendAsync(test, 1);
            var expected = number;
            await test.WaitAsync(() => Task.FromResult(node.GetRequiredService<QueueScript>().Calls.Count == expected));
            await Task.Delay(50, Ct);
        }

        await worker.StopAsync(Ct);
    }

    // ---- Telemetry ---------------------------------------------------------------------------------

    // No other test class uses this queue, and the tests of one class run one after the other.
    [Fact]
    public async Task Spec0126_FR028_CallsAreSpansUnderTheSendersTrace_AndMessagesAreCountedByQueue() {
        await using var test = await fixture.StartAsync(start: false);
        using var spans = new ActivityCollector(QueueTelemetry.ActivitySourceName);
        using var metrics = new MeterCollector(QueueTelemetry.MeterName);
        test.Script.Behavior = static call => Task.FromResult<Result>(call.Numbers[0] switch {
            0 when call.Attempt == 1 => throw new TimeoutException("once"),
            1 => AppError.BusinessRule("no"),
            _ => Result.Success()
        });
        using (var request = new Activity("a request").SetIdFormat(ActivityIdFormat.W3C).Start()) {
            await SendAsync(test, 0, 3);
            await test.StartWorkerAsync();
            await test.WaitAsync(async () => await test.CountAsync("waiting", "running") == 0 && await test.CountAsync("dead") == 1);
            await test.StopWorkerAsync();
            var calls = spans.Activities.Where(activity => activity.TraceId == request.TraceId).ToList();
            Assert.Equal(4, calls.Count);
            Assert.All(calls, call => Assert.Equal((Second, request.SpanId), (call.GetTag(QueueTelemetry.QueueTag), call.ParentSpanId)));
            Assert.Equal(2, calls.Count(static call => call.Status == ActivityStatusCode.Error));
        }

        Assert.Equal(4, Sum("elarion.queues.started"));
        Assert.Equal(1, Sum("elarion.queues.retried"));
        Assert.Equal((2, 1), (Sum("elarion.queues.ended", "done"), Sum("elarion.queues.ended", "dead")));
        Assert.Equal(4, metrics.Measurements.Count(static m => m.InstrumentName == "elarion.queues.call.duration" && m.HasTag(QueueTelemetry.QueueTag, Second)));

        long Sum(string instrument, string? outcome = null) {
            return metrics.Measurements.Where(m => m.InstrumentName == instrument && m.HasTag(QueueTelemetry.QueueTag, Second)
                                                   && (outcome is null || m.HasTag(QueueTelemetry.OutcomeTag, outcome)))
                .Sum(static m => Convert.ToInt64(m.Value));
        }
    }

    // ---- The lease --------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0126_FR016_ANodeThatCouldNotRenewInTime_StartsAnew_AndHandlesMessagesAgain() {
        await using var test = await fixture.StartAsync(start: false, configure: static options => options.LeaseDuration = TimeSpan.FromSeconds(1));
        await test.StartWorkerAsync();
        await test.WaitAsync(async () => await test.Host.ScalarAsync<long>("SELECT count(*) FROM elarion_queue_workers") == 1);
        // A transaction holds the row of its lease for longer than the lease lasts, and nobody takes it over meanwhile.
        await using (var scope = test.Host.CreateScope()) {
            await using var tx = await scope.Get<ISqlDatabase>().BeginTransactionAsync(Ct);
            await tx.ExecuteAsync($"SELECT 1 FROM elarion_queue_workers FOR UPDATE", Ct);
            await Task.Delay(2000, Ct);
            await tx.RollbackAsync(Ct);
        }

        await SendAsync(test, 3);
        await test.EmptyAsync();
        Assert.Equal(3, test.Numbers("f").Distinct().Count());
    }

    // ---- Configuration ----------------------------------------------------------------------------

    [Fact]
    public void Spec0126_FR019_TheConfiguration_SetsTheLimits_AndRefusesWhatIsNone() {
        var options = new QueuesOptions();
        options.ReadFrom(Section(("ByName:mail.send:PerNode", "0"), ("ByName:mail.send:AcrossNodes", "5"), ("ByName:mail.send:Weight", "8"),
            ("ByName:mail.send:Priority", "-2"), ("MaxConcurrency", "20"), ("WakeOtherNodes", "false")));
        var queue = options.ByName["mail.send"];
        Assert.Equal((0, 5, 8, -2), (queue.PerNode, queue.AcrossNodes, queue.Weight, queue.Priority));
        Assert.Equal((20, false), (options.MaxConcurrency, options.WakeOtherNodes));

        var refused = Assert.Throws<InvalidOperationException>(() => new QueuesOptions().ReadFrom(Section(("ByName:mail.send:Weight", "0"))));
        Assert.Contains("Elarion:Queues:ByName:mail.send:Weight", refused.Message);
        Assert.Throws<InvalidOperationException>(() => new QueuesOptions().ReadFrom(Section(("ByName:mail.send:AcrossNodes", "0"))));

        static IConfigurationSection Section(params (string Key, string Value)[] values) {
            return new ConfigurationBuilder()
                .AddInMemoryCollection(values.Select(static value => new KeyValuePair<string, string?>("Elarion:Queues:" + value.Key, value.Value)))
                .Build().GetSection(QueuesOptions.SectionName);
        }
    }

    [Fact]
    public void Spec0126_FR003_AQueueOfBatches_HasOneConsumer() {
        var single = new QueueHandlerDescriptor {
            Name = "a", Queues = ["shared"], OpenAsync = static (_, _, _) => default, DispatchAsync = static (_, _, _) => default
        };
        Assert.Equal(["shared"], new QueueCatalog([single, single with { Name = "b" }], []).Queues.Select(static queue => queue.Name));
        Assert.Throws<InvalidOperationException>(() => new QueueCatalog([single, single with { Name = "b", BatchSize = 2 }], []));
        Assert.Throws<ArgumentException>(() => new QueueCatalog([single], []).QueueOf("a", "another"));
    }
}
