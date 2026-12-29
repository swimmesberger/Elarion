using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Coordination;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Coordination;

/// <summary>One node of a host on PostgreSQL, with nothing but its database.</summary>
internal sealed class HintNode : IAsyncDisposable {
    private readonly ServiceProvider _provider;

    private HintNode(ServiceProvider provider) {
        _provider = provider;
    }

    public IServiceProvider Services => _provider;

    public JobLogs Logs => _provider.GetRequiredService<JobLogs>();

    public INodeHints Hints => _provider.GetRequiredService<INodeHints>();

    public PostgreSqlHints PostgreSql => (PostgreSqlHints)Hints;

    public FakeTimeProvider Time => (FakeTimeProvider)_provider.GetRequiredService<TimeProvider>();

    public OtherNodesCheck Check => _provider.GetServices<IHostedService>().OfType<OtherNodesCheck>().Single();

    public static HintNode On(string connectionString, bool several = true, string? schema = null,
        Action<IServiceCollection>? configure = null) {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(DateTimeOffset.UtcNow));
        services.AddSingleton<JobLogs>();
        services.AddLogging(static logging => logging.SetMinimumLevel(LogLevel.Debug));
        services.AddSingleton<ILoggerProvider>(static sp => sp.GetRequiredService<JobLogs>());
        services.AddElarionPostgreSql(connectionString, schema: schema);
        if (several) services.AddSeveralNodes();
        configure?.Invoke(services);
        return new HintNode(services.BuildServiceProvider());
    }

    /// <summary>Uses a connection, which the pool then keeps open: from now on another node can see this one.</summary>
    public async Task ConnectAsync() {
        await using var command = _provider.GetRequiredService<NpgsqlDataSource>().CreateCommand("SELECT 1");
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() {
        return _provider.DisposeAsync();
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlNodeHintsTests(PostgreSqlMigrationsFixture fixture)
    : NodeHintsContractTests, IClassFixture<PostgreSqlMigrationsFixture>, IAsyncLifetime {
    private readonly List<IAsyncDisposable> _nodes = [];
    private string _database = "";

    // Short, so that a test takes a moment, and long enough for a machine that runs the whole suite.
    private static readonly PostgreSqlHintTimings Quick = new() {
        QuietInterval = TimeSpan.FromMilliseconds(200), CallerTimeout = TimeSpan.FromSeconds(1), ProbeTimeout = TimeSpan.FromSeconds(3),
        InitialReconnectDelay = TimeSpan.FromMilliseconds(50), MaxReconnectDelay = TimeSpan.FromMilliseconds(200)
    };

    public async ValueTask InitializeAsync() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        _database = await fixture.CreateDatabaseAsync(Ct);
    }

    public async ValueTask DisposeAsync() {
        foreach (var node in _nodes) await node.DisposeAsync();
    }

    private protected override Task<(INodeHints Sender, INodeHints Hearer)> NodesAsync() {
        return Task.FromResult((Node().Hints, Node().Hints));
    }

    // FR-016.
    [Fact]
    public async Task Spec0150_FR016_ANodeHoldsOneConnection_WhateverListens() {
        var node = Node();
        var log = new HintLog();
        await using var one = node.Hints.Listen("one", log);
        await using var two = node.Hints.Listen("two", log);
        await HeardAsync(log, 2);
        await using var three = node.Hints.Listen("three", log);
        await HeardAsync(log, 3);

        (await CountAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND query ~ 'LISTEN|SELECT 1$'"))
            .Should().Be(1);
        node.PostgreSql.Establishments.Should().Be(1);
    }

    // FR-012, FR-013.
    [Fact]
    public async Task Spec0150_FR012_ANodeWhoseConnectionIsCut_SaysSo_AndHearsAgain() {
        var node = Node(Quick);
        var log = new HintLog();
        await using var _ = node.Hints.Listen("one", log);
        await HeardAsync(log, 1);
        node.PostgreSql.IsHearing.Should().BeTrue();

        await ExecuteAsync($"SELECT pg_terminate_backend({node.PostgreSql.ListenerProcessId})");
        await HeardAsync(log, 2);

        log.Interruptions.Should().Be(1);
        await node.Hints.SendAsync("one", "again");
        (await node.Hints.CatchUpAsync(Ct)).Should().BeTrue();
        log.Heard.Should().Equal("again");
        node.Logs.Entries.Count(static entry => entry.Level == LogLevel.Warning).Should().Be(1);
        node.Logs.Has(LogLevel.Information, "hears the others again").Should().BeTrue();
    }

    // FR-013: a connection that neither delivers nor fails.
    [Fact]
    public async Task Spec0150_FR013_AConnectionThatIsDeadWithoutAnError_IsNoticed_AndMeanwhileNobodyCatchesUp() {
        await using var network = new CountingForwarder(_database);
        var node = Node(Quick, network.ConnectionString);
        var log = new HintLog();
        await using var _ = node.Hints.Listen("one", log);
        await HeardAsync(log, 1);

        network.IsSilent = true;
        (await node.Hints.CatchUpAsync(Ct)).Should().BeFalse();
        // Whoever gets this answer goes on, so the cache must know by then that it may have missed something.
        log.Interruptions.Should().Be(1);
        (await node.Hints.CatchUpAsync(Ct)).Should().BeFalse();
        node.PostgreSql.IsHearing.Should().BeFalse();
        network.IsSilent = false;

        await HeardAsync(log, 2);
        (await node.Hints.CatchUpAsync(Ct)).Should().BeTrue();
    }

    [Fact]
    public async Task Spec0150_FR013_AConnectionThatIsDeadWithoutAnError_IsNoticed_WhenNobodyAsks() {
        await using var network = new CountingForwarder(_database);
        var node = Node(Quick, network.ConnectionString);
        var log = new HintLog();
        await using var _ = node.Hints.Listen("one", log);
        await HeardAsync(log, 1);

        network.IsSilent = true;

        await Wait.UntilAsync(() => log.Interruptions == 1);
        node.PostgreSql.IsHearing.Should().BeFalse();
        network.IsSilent = false;
        await HeardAsync(log, 2);
    }

    // A page that subscribes first after the connection has died: its LISTEN is what waits then, and not the question of a quiet node.
    [Fact]
    public async Task Spec0150_FR013_AConnectionThatIsDeadWithoutAnError_IsNoticed_ByAFurtherListener() {
        await using var network = new CountingForwarder(_database);
        var node = Node(Quick with { QuietInterval = TimeSpan.FromMinutes(5) }, network.ConnectionString);
        var (log, further) = (new HintLog(), new HintLog());
        await using var _ = node.Hints.Listen("one", log);
        await HeardAsync(log, 1);

        network.IsSilent = true;
        await using var __ = node.Hints.Listen("two", further);

        await Wait.UntilAsync(() => log.Interruptions == 1);
        (await node.Hints.CatchUpAsync(Ct)).Should().BeFalse();
        further.Listenings.Should().Be(0);
        network.IsSilent = false;
        await HeardAsync(log, 2);
        await HeardAsync(further, 1);
    }

    [Fact]
    public async Task Spec0150_FR016_AListenerThatComesWhileTheLastOneLeaves_IsHeard() {
        // A busy machine may need longer than the two seconds after which a node says that it does not hear. A question that got lost
        // still fails: nothing but the question ends the wait within the time the caller gives it.
        var node = Node(PostgreSqlHintTimings.Default with {
            CallerTimeout = TimeSpan.FromSeconds(30), ProbeTimeout = TimeSpan.FromSeconds(30), QuietInterval = TimeSpan.FromMinutes(5)
        });
        for (var round = 0; round < 30; round++) {
            var log = new HintLog();
            var leaving = node.Hints.Listen("one", new HintLog());
            if (round % 2 == 0) await Wait.UntilAsync(() => node.PostgreSql.IsHearing);
            var left = leaving.DisposeAsync();
            await using var _ = node.Hints.Listen("one", log);
            await left;
            await HeardAsync(log, 1);

            await node.Hints.SendAsync("one", "a");
            (await node.Hints.CatchUpAsync(Ct)).Should().BeTrue();
            log.Heard.Should().Equal("a");
            log.Interruptions.Should().Be(0);
        }
    }

    // Npgsql forgets a cancellation that comes while a wait begins. Whoever caught up then waited four seconds, for a no.
    [Fact]
    public async Task Spec0150_FR009_AnInterruptionWhileTheWaitBegins_EndsIt() {
        using var interrupt = new CancellationTokenSource();

        var waiting = PostgreSqlHints.InterruptibleAsync(token => {
            interrupt.Cancel();
            return token.IsCancellationRequested ? ForgottenAsync() : UntilCancelledAsync(token);
        }, interrupt.Token);

        await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();

        static Task<bool> ForgottenAsync() {
            return Task.FromResult(false);
        }

        static async Task<bool> UntilCancelledAsync(CancellationToken token) {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return true;
        }
    }

    // What the one above rests on: a wait of Npgsql that has returned its task reads, and a cancellation ends it.
    [Fact]
    public async Task Spec0150_FR009_AWaitThatHasBegun_IsEndedByAnInterruption_AndTheConnectionGoesOn() {
        await using var connection = new NpgsqlConnection(_database);
        await connection.OpenAsync(Ct);
        for (var round = 0; round < 20; round++) {
            var waiting = PostgreSqlHints.InterruptibleAsync(token => connection.WaitAsync(TimeSpan.FromMinutes(5), token),
                new CancellationToken(true));

            await FluentActions.Awaiting(() => waiting.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Should().ThrowAsync<OperationCanceledException>();
            await using var command = new NpgsqlCommand("SELECT 1", connection);
            (await command.ExecuteScalarAsync(Ct)).Should().Be(1);
        }
    }

    // The loop of the listener that left still runs when the next one comes, and what it takes back as it ends is not the other's.
    [Fact]
    public async Task Spec0150_FR016_AListenerThatComesWhileTheLoopOfTheLastOneIsHeldUp_GoesOnHearing() {
        var node = Node();
        using var held = new HeldListener();
        var leaving = node.Hints.Listen("one", held);
        await Wait.UntilAsync(() => node.PostgreSql.IsHearing);
        node.Hints.Send("one", "a");
        await Wait.UntilAsync(() => held.IsHeld);

        var left = leaving.DisposeAsync();
        var log = new HintLog();
        await using var _ = node.Hints.Listen("two", log);
        await Task.Delay(500, Ct);
        held.Release();
        await left;

        await HeardAsync(log, 1);
        (await node.Hints.CatchUpAsync(Ct)).Should().BeTrue();
        log.Interruptions.Should().Be(0);
    }

    private sealed class HeldListener : INodeHintListener, IDisposable {
        private readonly ManualResetEventSlim _released = new();

        public volatile bool IsHeld;

        public void Received(string text) {
            IsHeld = true;
            _released.Wait(TimeSpan.FromSeconds(30));
        }

        public void Listening() {
        }

        public void Release() {
            _released.Set();
        }

        public void Dispose() {
            _released.Dispose();
        }
    }

    [Fact]
    public void Spec0150_FR013_TheDefaultTimings_NoticeADeadConnectionWithinFifteenSeconds() {
        var timings = PostgreSqlHintTimings.Default;

        // Npgsql waits two seconds more for a statement it could not cancel.
        (timings.QuietInterval + timings.ProbeTimeout + TimeSpan.FromSeconds(2)).Should().BeLessThan(TimeSpan.FromSeconds(15));
        (timings.QuietInterval + timings.CallerTimeout).Should().BeLessThan(TimeSpan.FromSeconds(15));
    }

    // FR-013: a pooler in transaction mode takes the LISTEN and never delivers anything. Another database does the same.
    [Fact]
    public async Task Spec0150_FR013_ANodeThatDoesNotHearItself_DoesNotCountAsHearing_AndTheLogNamesTheOption() {
        var deaf = await fixture.CreateDatabaseAsync(Ct);
        var node = Node(Quick with { EchoTimeout = TimeSpan.FromMilliseconds(300) }, configure: services =>
            services.AddElarionNodeHints(options => options.ConnectionString = deaf));
        var log = new HintLog();
        await using var _ = node.Hints.Listen("one", log);

        await Wait.UntilAsync(() => node.Logs.Has(LogLevel.Warning, "'Elarion:Hints:ConnectionString'"));
        (await node.Hints.CatchUpAsync(Ct)).Should().BeFalse();

        log.Listenings.Should().Be(0);
        // Said once, although it goes on trying.
        await Task.Delay(1000, Ct);
        node.Logs.Entries.Count(static entry => entry.Level == LogLevel.Warning).Should().Be(1);
    }

    // FR-031: the connection of its own is used for listening, and what is sent over the host's arrives there.
    [Fact]
    public async Task Spec0150_FR031_AConnectionOfItsOwn_IsWhereTheNodeListens() {
        await using var direct = new CountingForwarder(_database);
        var node = Node(configure: services => services.AddElarionNodeHints(options => options.ConnectionString = direct.ConnectionString));
        var log = new HintLog();
        await using var _ = node.Hints.Listen("one", log);
        await HeardAsync(log, 1);

        direct.Received.Should().BePositive();
        await node.Hints.SendAsync("one", "a");
        (await node.Hints.CatchUpAsync(Ct)).Should().BeTrue();
        log.Heard.Should().Equal("a");
    }

    // FR-031.
    [Theory]
    [InlineData("first", "second")]
    [InlineData("a_schema_whose_name_is_as_long_as_one_can_be_in_postgresql_first", "a_schema_whose_name_is_as_long_as_one_can_be_in_postgresql_secnd")]
    public async Task Spec0150_FR031_TwoApplicationsInSchemasOfTheirOwn_DoNotHearEachOther(string firstSchema, string secondSchema) {
        var (first, same, second) = (Node(schema: firstSchema), Node(schema: firstSchema), Node(schema: secondSchema));
        var (ofSame, ofSecond) = (new HintLog(), new HintLog());
        await using var _ = same.Hints.Listen("elarion_client_events", ofSame);
        await using var __ = second.Hints.Listen("elarion_client_events", ofSecond);
        await HeardAsync(ofSame, 1);
        await HeardAsync(ofSecond, 1);

        await first.Hints.SendAsync("elarion_client_events", "a");
        (await same.Hints.CatchUpAsync(Ct)).Should().BeTrue();
        (await second.Hints.CatchUpAsync(Ct)).Should().BeTrue();

        ofSame.Heard.Should().Equal("a");
        ofSecond.Heard.Should().BeEmpty();
    }

    // The same database and no schema: only the setting tells the two apart.
    [Fact]
    public async Task Spec0150_FR031_TwoApplicationsWithAScopeOfTheirOwn_DoNotHearEachOther() {
        var (first, same, second) = (InScope("first"), InScope("first"), InScope("second"));
        var (ofSame, ofSecond) = (new HintLog(), new HintLog());
        await using var _ = same.Hints.Listen("one", ofSame);
        await using var __ = second.Hints.Listen("one", ofSecond);
        await HeardAsync(ofSame, 1);
        await HeardAsync(ofSecond, 1);

        await first.Hints.SendAsync("one", "a");
        (await same.Hints.CatchUpAsync(Ct)).Should().BeTrue();
        (await second.Hints.CatchUpAsync(Ct)).Should().BeTrue();

        ofSame.Heard.Should().Equal("a");
        ofSecond.Heard.Should().BeEmpty();

        HintNode InScope(string scope) {
            return Node(configure: services => services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection([KeyValuePair.Create<string, string?>("Elarion:Hints:Scope", scope)]).Build()));
        }
    }

    // Nodes of the version before this one use the plain name (FR-030).
    [Fact]
    public async Task Spec0150_FR030_WithoutASchema_TheChannelIsTheOneOfTheVersionBefore() {
        var node = Node();
        await using var before = new NpgsqlConnection(_database);
        await before.OpenAsync(Ct);
        string? channel = null;
        before.Notification += (_, args) => channel = args.Channel;
        await using (var listen = new NpgsqlCommand("LISTEN elarion_client_events", before)) await listen.ExecuteNonQueryAsync(Ct);

        await node.Hints.SendAsync("elarion_client_events", "a");
        await before.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        channel.Should().Be("elarion_client_events");
    }

    // FR-015.
    [Fact]
    public async Task Spec0150_FR015_WhatCannotBeSent_IsSentOnceTheDatabaseIsBack_InItsOrder() {
        await using var network = new CountingForwarder(_database);
        var (sender, hearer) = (Node(Quick, network.ConnectionString), Node());
        var log = new HintLog();
        await using var _ = hearer.Hints.Listen("one", log);
        await HeardAsync(log, 1);

        network.IsAway = true;
        for (var i = 0; i < 120; i++) sender.Hints.Send("one", i.ToString());
        sender.Hints.Send("one", "119");
        await Wait.UntilAsync(() => sender.Logs.Has(LogLevel.Debug, "it is tried again"));
        log.Heard.Should().BeEmpty();
        network.IsAway = false;

        await Wait.UntilAsync(() => log.Heard.Count >= 120);
        log.Heard.Should().Equal(Enumerable.Range(0, 120).Select(static i => i.ToString()));
        sender.Logs.Entries.Should().NotContain(static entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task Spec0150_FR015_WhatCannotBeSentForAMinute_IsDropped_AndTheLogSaysSo() {
        await using var network = new CountingForwarder(_database);
        var sender = Node(Quick with { RetryFor = TimeSpan.FromMilliseconds(400) }, network.ConnectionString);
        network.IsAway = true;

        sender.Hints.Send("one", "a");
        sender.Hints.Send("one", "b");

        await Wait.UntilAsync(() => sender.Logs.Has(LogLevel.Warning, "are dropped"));
        sender.Logs.Entries.Single(static entry => entry.Level == LogLevel.Warning).Message.Should().StartWith("2 hint(s)");
        PostgreSqlHintTimings.Default.RetryFor.Should().Be(TimeSpan.FromMinutes(1));
    }

    // The command has committed and is answered: its own node must not go on answering what it has evicted.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0150_FR001_AHintThatIsNotOutInTime_IsHeardByItsOwnNodeAllTheSame(bool isDropped) {
        await using var network = new CountingForwarder(_database);
        var timings = Quick with { RetryFor = isDropped ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromMinutes(1) };
        // It listens past the network that fails, so it counts as hearing.
        var node = Node(timings, network.ConnectionString, configure: services =>
            services.AddElarionNodeHints(options => options.ConnectionString = _database));
        var log = new HintLog();
        await using var _ = node.Hints.Listen("one", log);
        await HeardAsync(log, 1);

        if (isDropped) network.IsAway = true;
        else network.IsSilent = true;
        await node.Hints.SendAsync("one", "a", Task.FromResult(true));

        log.Heard.Should().Equal("a");
        (await node.Hints.CatchUpAsync(Ct)).Should().BeTrue();
        log.Interruptions.Should().Be(0);
        network.IsSilent = false;
    }

    [Fact]
    public async Task Spec0150_FR015_WhenTooManyHintsWait_TheOldestGo_AndTheLogSaysSoOnce() {
        await using var network = new CountingForwarder(_database);
        var (sender, hearer) = (Node(Quick, network.ConnectionString), Node());
        var log = new HintLog();
        await using var _ = hearer.Hints.Listen("one", log);
        await HeardAsync(log, 1);
        network.IsAway = true;

        for (var i = 0; i < PostgreSqlHints.MaxWaiting + 500; i++) sender.Hints.Send("one", i.ToString());
        sender.Logs.Entries.Where(static entry => entry.Level == LogLevel.Warning).Should().ContainSingle()
            .Which.Message.Should().Contain("10000 hints wait");
        network.IsAway = false;

        await Wait.UntilAsync(() => log.Heard.Contains((PostgreSqlHints.MaxWaiting + 499).ToString()), TimeSpan.FromSeconds(60));
        // One statement was perhaps on its way when they became too many.
        log.Heard.Count.Should().BeInRange(PostgreSqlHints.MaxWaiting, PostgreSqlHints.MaxWaiting + 50);
        sender.Logs.Entries.Count(static entry => entry.Level == LogLevel.Warning).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0150_FR015_ANodeThatStops_SendsWhatWaits(bool isAsync) {
        var hearer = Node();
        var log = new HintLog();
        await using var _ = hearer.Hints.Listen("one", log);
        await HeardAsync(log, 1);
        var sender = HintNode.On(_database);

        for (var i = 0; i < 200; i++) sender.Hints.Send("one", i.ToString());
        if (isAsync) await sender.DisposeAsync();
        else ((ServiceProvider)sender.Services).Dispose();

        (await hearer.Hints.CatchUpAsync(Ct)).Should().BeTrue();
        log.Heard.Should().HaveCount(200);
    }

    // FR-013, the metric.
    [Fact]
    public async Task Spec0150_FR013_AMetricSaysWhetherTheNodeHears() {
        var node = Node(Quick);
        var log = new HintLog();
        var values = new List<int>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, self) => {
            if (instrument.Name == "elarion.hints.listening") self.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<int>((_, value, _, _) => values.Add(value));
        listener.Start();

        await using (node.Hints.Listen("one", log)) {
            await HeardAsync(log, 1);
            listener.RecordObservableInstruments();
        }

        // Other tests run beside this one, and their nodes are in it as well; the next test asks this one alone.
        values.Should().Contain(1);
    }

    [Fact]
    public async Task Spec0150_FR013_TheMetricIsZeroWhileTheNodeDoesNotHear_AndHasNothingToSayOfOneThatNeedNot() {
        var node = Node(Quick);
        NodeHintTelemetry.Measure(node.PostgreSql).Should().BeNull();
        var listener = new MeasuringListener(node.PostgreSql);
        await using (node.Hints.Listen("one", listener)) {
            await Wait.UntilAsync(() => listener.WhenHearing.Count == 1);
            await ExecuteAsync($"SELECT pg_terminate_backend({node.PostgreSql.ListenerProcessId})");
            await Wait.UntilAsync(() => listener.WhenHearing.Count == 2);
        }

        listener.WhenHearing.Should().Equal(1, 1);
        listener.WhenInterrupted.Should().Equal(0);
        NodeHintTelemetry.Measure(node.PostgreSql).Should().BeNull();
    }

    // Asks for the measurement at the moments at which it changes.
    private sealed class MeasuringListener(PostgreSqlHints node) : INodeHintListener {
        public ConcurrentQueue<int?> WhenHearing { get; } = new();

        public ConcurrentQueue<int?> WhenInterrupted { get; } = new();

        public void Received(string text) {
        }

        public void Listening() {
            WhenHearing.Enqueue(NodeHintTelemetry.Measure(node));
        }

        public void Interrupted() {
            WhenInterrupted.Enqueue(NodeHintTelemetry.Measure(node));
        }
    }

    // FR-035.
    [Fact]
    public async Task Spec0150_FR035_ASecondNodeWithoutTheSetting_IsWarnedAboutAfterAMinute_Once() {
        var (first, second) = (Node(several: false), Node(several: false));
        await first.ConnectAsync();
        await second.Check.StartAsync(Ct);
        await Wait.UntilAsync(() => second.Check.Asked == 1);
        second.Logs.Entries.Should().NotContain(static entry => entry.Level >= LogLevel.Warning);

        await AskAgainAsync(second);
        await AskAgainAsync(second);

        second.Logs.Entries.Where(static entry => entry.Level == LogLevel.Warning).Should().ContainSingle()
            .Which.Message.Should().Contain("Elarion:SeveralNodes");
        await second.Check.StopAsync(Ct);
    }

    [Fact]
    public async Task Spec0150_FR035_ADeploymentThatOverlaps_IsNoMistake_AndTheNewNodeLooksAtEverythingOnceTheOldOneHasGone() {
        var old = HintNode.On(_database, false);
        var node = Node(several: false);
        var log = new HintLog();
        await using var _ = node.Hints.Listen("one", log);
        await old.ConnectAsync();
        await node.Check.StartAsync(Ct);
        await Wait.UntilAsync(() => node.Check.Asked == 1);

        await old.DisposeAsync();
        await Wait.UntilAsync(async () => await CountAsync(
            "SELECT count(DISTINCT application_name) FROM pg_stat_activity WHERE datname = current_database() AND application_name ~ 'elarion:'") == 1);
        await AskAgainAsync(node);

        await HeardAsync(log, 2);
        log.Interruptions.Should().Be(0);
        node.Logs.Entries.Should().NotContain(static entry => entry.Level >= LogLevel.Warning);
        await node.Check.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task Spec0150_FR035_ANodeThatIsAlone_AsksTwiceAndNeverAgain() {
        // An application in a schema of its own and the connections of the test are no other node.
        var (other, node) = (Node(several: false, schema: "other"), Node(several: false));
        await other.ConnectAsync();
        var log = new HintLog();
        await using var _ = node.Hints.Listen("one", log);

        await node.Check.StartAsync(Ct);
        await Wait.UntilAsync(() => node.Check.Asked == 1);
        await AskAgainAsync(node);
        await node.Check.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        node.Check.Asked.Should().Be(2);
        log.Listenings.Should().Be(1);
        node.Logs.Entries.Should().NotContain(static entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task Spec0150_FR035_OneOfSeveralNodes_AsksNothing() {
        var node = Node();

        await node.Check.StartAsync(Ct);
        await node.Check.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        node.Check.Asked.Should().Be(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("an application whose name is far too long for what PostgreSQL keeps of it")]
    [InlineData("Übersicht für Zürich")]
    public async Task Spec0150_FR035_TheMarkOfANode_IsWholeInTheApplicationName(string? name) {
        var connection = new NpgsqlConnectionStringBuilder(_database) { ApplicationName = name }.ConnectionString;
        var (first, second) = (Node(connection: connection, several: false), Node(connection: connection, several: false));
        await first.ConnectAsync();
        await second.ConnectAsync();

        var others = await second.Services.GetRequiredService<INodeHintsProvider>().FindOtherNodesAsync(Ct);

        var own = first.Services.GetRequiredService<NpgsqlDataSource>().ConnectionString;
        others.Should().Equal(new NpgsqlConnectionStringBuilder(own).ApplicationName);
    }

    // The clock moves only once the node waits for it.
    private static async Task AskAgainAsync(HintNode node) {
        var asked = node.Check.Asked;
        await Wait.UntilAsync(() => {
            node.Time.Advance(OtherNodesCheck.Interval);
            return node.Check.Asked > asked;
        });
    }

    private HintNode Node(PostgreSqlHintTimings? timings = null, string? connection = null, bool several = true, string? schema = null,
        Action<IServiceCollection>? configure = null) {
        var node = HintNode.On(connection ?? _database, several, schema, services => {
            if (timings is not null) services.AddSingleton(timings);
            configure?.Invoke(services);
        });
        _nodes.Add(node);
        return node;
    }

    private async Task<long> CountAsync(string sql) {
        await using var connection = new NpgsqlConnection(_database);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task ExecuteAsync(string sql) {
        await using var connection = new NpgsqlConnection(_database);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
