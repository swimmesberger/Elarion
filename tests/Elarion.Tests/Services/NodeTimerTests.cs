using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions.Scheduling;
using Elarion.Hosting;
using Elarion.Pipeline;
using Elarion.Scheduling;
using Elarion.Tests.Authorization;
using Elarion.Tests.Operations;
using Elarion.Tests.Timers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Services;

/// <summary>
/// Node timers (spec 0069, FR-025 to FR-030): the service that repeats a method with <c>[NodeTimer]</c> in memory on every
/// node. The clock is a <see cref="FakeTimeProvider"/> that reports each wait the service arms, so a test moves it only
/// once the service waits, and nothing waits on the wall clock but for a run's continuation.
/// </summary>
public sealed class NodeTimerTests {
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0069_FR025_ATimer_RunsAtTheStart_AndAgainWhenTheIntervalHasPassedSinceTheEndOfTheRunBefore() {
        var clock = new Clock();
        var runs = new Runs();
        var started = clock.GetUtcNow();
        // Each run takes two minutes of the clock, so a wait counted from the start of a run would be three minutes.
        var timer = Timer("five.minutes", "5m", async (_, _) => {
            runs.Record(clock.GetUtcNow());
            clock.Advance(TimeSpan.FromMinutes(2));
            await Task.Yield();
        });
        await using var node = await StartAsync(clock, timer);

        (await runs.NextAsync()).Should().Be(started);
        (await clock.NextWaitAsync()).Should().Be(TimeSpan.FromMinutes(5));
        clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        runs.Count.Should().Be(1, "the interval counts from the end of the run");
        clock.Advance(TimeSpan.FromSeconds(1));

        (await runs.NextAsync()).Should().Be(started + TimeSpan.FromMinutes(7));
        (await clock.NextWaitAsync()).Should().Be(TimeSpan.FromMinutes(5));
        clock.Advance(TimeSpan.FromMinutes(5));
        (await runs.NextAsync()).Should().Be(started + TimeSpan.FromMinutes(14));
    }

    [Fact]
    public async Task Spec0069_FR025_AnInitialDelay_PutsOffTheFirstRun() {
        var clock = new Clock();
        var runs = new Runs();
        var started = clock.GetUtcNow();
        var timer = Timer("delayed", "5m", Record(runs, clock)) with { InitialDelay = "30s" };
        await using var node = await StartAsync(clock, timer);

        (await clock.NextWaitAsync()).Should().Be(TimeSpan.FromSeconds(30));
        runs.Count.Should().Be(0);
        clock.Advance(TimeSpan.FromSeconds(30));

        (await runs.NextAsync()).Should().Be(started + TimeSpan.FromSeconds(30));
        (await clock.NextWaitAsync()).Should().Be(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task Spec0069_FR025_WithThreeNodes_TheTimerRunsOnEachOfThem() {
        var ran = new ConcurrentBag<int>();
        var nodes = new List<Node>();
        try {
            for (var i = 0; i < 3; i++) {
                var id = i;
                var runs = new Runs();
                nodes.Add(await StartAsync(new Clock(), Timer("every.node", "5m", (_, _) => {
                    ran.Add(id);
                    runs.Record(default);
                    return ValueTask.CompletedTask;
                })));
                await runs.NextAsync();
            }

            ran.Should().BeEquivalentTo(new[] { 0, 1, 2 }, "nothing coordinates a node timer across nodes");
        }
        finally {
            foreach (var node in nodes)
                await node.DisposeAsync();
        }
    }

    [Fact]
    public async Task Spec0069_FR026_ARun_HasAScopeOfItsOwn() {
        var clock = new Clock();
        var runs = new Channel<Guid>();
        var timer = Timer("scoped", "1m", (services, _) => {
            runs.Write(services.GetRequiredService<ScopeProbe>().Id);
            return ValueTask.CompletedTask;
        });
        await using var node = await StartAsync(clock, timer, static services => services.AddScoped<ScopeProbe>());

        var first = await runs.ReadAsync();
        await clock.NextWaitAsync();
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = await runs.ReadAsync();

        second.Should().NotBe(first);
    }

    // The pages show this class, so it has to work as they show it (ADR-0324): the module registers it, a run fills it, and
    // whoever reads it gets what the run loaded.
    [Fact]
    public async Task Spec0069_FR039_ASingleton_KeepsWhatItsTimerLoaded_WithAScopedServiceOfEachRun() {
        var clock = new Clock();
        var loads = new PriceListLoads();
        await using var node = await StartAsync(clock, null, services => {
            services.AddSingleton(loads);
            services.AddScoped<IPriceLists, PriceListsOfARun>();
            TimerTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        });
        using var reader = node.Services.CreateScope();

        await clock.NextWaitAsync();
        reader.ServiceProvider.GetRequiredService<PriceListCache>().Current.Should().Be(new PriceList(1));
        clock.Advance(TimeSpan.FromMinutes(5));
        await clock.NextWaitAsync();

        reader.ServiceProvider.GetRequiredService<PriceListCache>().Current.Should().Be(new PriceList(2));
        loads.Services.Should().HaveCount(2).And.OnlyHaveUniqueItems("each run has a scope of its own")
            .And.OnlyContain(static lists => lists.HasEnded, "the scope ends with the run");
    }

    // Spec 0088, scenario "The application sends a handler and it runs": a run sends through the handler sender of its
    // scope, calling nothing first, what ApplicationSends sends; the handler that is no operation runs, who may call the
    // operations is not asked, and their resource rule is, against the run's scope, which has no user.
    [Fact]
    public async Task Spec0088_TheApplicationSendsAHandlerAndItRuns_FromANodeTimer() {
        var clock = new Clock();
        var answers = new Channel<string>();
        var runs = new HandlerRuns();
        var timer = Timer("sends", "1m", async (services, ct) => answers.Write(await ApplicationSends.SendAsync(services, ct)));
        await using var node = await StartAsync(clock, timer,
            services => ApplicationSends.AddModule(services, runs, new ApplicationSends.NotesOfEd()));

        (await answers.ReadAsync()).Should().Be(ApplicationSends.WithoutAUser);
        runs.Ran.Should().Equal(ApplicationSends.RanWithoutAUser);
    }

    [Fact]
    public async Task Spec0069_FR026_AHostWithoutADatabase_RunsATimer_ThatAComposedModuleRegistered() {
        var runs = new Runs();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Production
        });
        builder.Services.AddLogging();
        ElarionComposition.Compose(builder, static elarion => elarion.UseInMemory(),
            elarion => elarion.Services.AddSingleton(Timer("composed", "5m", (_, _) => {
                runs.Record(default);
                return ValueTask.CompletedTask;
            })),
            static (services, validate) => services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));

        using var host = builder.Build();
        await host.StartAsync(Ct);
        await runs.NextAsync();
        await host.StopAsync(Ct);

        host.Services.GetServices<IHostedService>().OfType<NodeTimerService>().Should().ContainSingle();
    }

    [Fact]
    public void Spec0069_FR026_AHostWhoseModulesHaveNoTimer_GetsNoTimerService() {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        ElarionComposition.Compose(builder, static elarion => elarion.UseInMemory(), static _ => { },
            static (services, _) => services.BuildServiceProvider());

        builder.Services.Should().NotContain(static d => d.ImplementationType == typeof(NodeTimerService));
    }

    [Fact]
    public async Task Spec0069_FR027_ARunThatThrows_IsLogged_AndTheNextRunComesAfterTheInterval() {
        var clock = new Clock();
        var runs = new Runs();
        var logs = new Logs();
        var timer = Timer("throws.once", "5m", (_, _) => {
            runs.Record(clock.GetUtcNow());
            return runs.Count == 1
                ? ValueTask.FromException(new InvalidOperationException("the catalog is not reachable"))
                : ValueTask.CompletedTask;
        });
        var started = clock.GetUtcNow();
        await using var node = await StartAsync(clock, timer, logs: logs);

        await runs.NextAsync();
        (await clock.NextWaitAsync()).Should().Be(TimeSpan.FromMinutes(5));
        clock.Advance(TimeSpan.FromMinutes(5));

        (await runs.NextAsync()).Should().Be(started + TimeSpan.FromMinutes(5));
        var error = logs.Entries.Should().ContainSingle(static e => e.Level == LogLevel.Error).Which;
        error.Message.Should().Contain("Test.throws.once");
        error.Exception.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("the catalog is not reachable");
    }

    [Fact]
    public async Task Spec0069_FR028_TheValues_AcceptAPlaceholder_AndAChangedValueEndsTheWait() {
        var clock = new Clock();
        var runs = new Runs();
        var configuration = Configuration(("Catalog:Interval", "10m"));
        var timer = Timer("configured", "${Catalog:Interval:-1h}", Record(runs, clock));
        var started = clock.GetUtcNow();
        await using var node = await StartAsync(clock, timer, configuration: configuration);

        await runs.NextAsync();
        (await clock.NextWaitAsync()).Should().Be(TimeSpan.FromMinutes(10));
        clock.Advance(TimeSpan.FromMinutes(4));
        Change(configuration, "Catalog:Interval", "5m");

        (await clock.NextWaitAsync()).Should().Be(TimeSpan.FromMinutes(1), "five minutes have passed of the new five");
        clock.Advance(TimeSpan.FromMinutes(1));
        (await runs.NextAsync()).Should().Be(started + TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task Spec0069_FR028_ATimerSwitchedOffByAPlaceholder_DoesNotRun_UntilItIsSwitchedOn() {
        var clock = new Clock();
        var runs = new Runs();
        var configuration = Configuration();
        var timer = Timer("switched", "5m", Record(runs, clock)) with {
            Enabled = "${Catalog:Refresh:-false}", InitialDelay = "${Catalog:Delay:-0s}"
        };
        await using var node = await StartAsync(clock, timer, configuration: configuration);

        (await clock.NextWaitAsync()).Should().Be(TimeSpan.FromMinutes(5), "a timer that is off looks again after an interval");
        clock.Advance(TimeSpan.FromMinutes(5));
        (await clock.NextWaitAsync()).Should().Be(TimeSpan.FromMinutes(5));
        runs.Count.Should().Be(0);

        Change(configuration, "Catalog:Refresh", "true");

        (await runs.NextAsync()).Should().Be(clock.GetUtcNow());
    }

    [Fact]
    public async Task Spec0069_FR028_AValueThatTurnsUnusable_IsLogged_AndTheTimerKeepsItsLastValues() {
        var clock = new Clock();
        var runs = new Runs();
        var logs = new Logs();
        var configuration = Configuration(("Catalog:Interval", "10m"));
        var timer = Timer("turns.bad", "${Catalog:Interval}", Record(runs, clock));
        await using var node = await StartAsync(clock, timer, configuration: configuration, logs: logs);

        await runs.NextAsync();
        (await clock.NextWaitAsync()).Should().Be(TimeSpan.FromMinutes(10));
        Change(configuration, "Catalog:Interval", "soon");

        (await clock.NextWaitAsync()).Should().Be(TimeSpan.FromMinutes(10));
        logs.Entries.Should().ContainSingle(static e => e.Level == LogLevel.Error).Which.Message
            .Should().Contain("Test.turns.bad").And.Contain("'soon' cannot be read");
        clock.Advance(TimeSpan.FromMinutes(10));
        await runs.NextAsync();
    }

    [Theory]
    [InlineData("0 0 8 * * *", "is a cron expression*[Schedule]")]
    [InlineData("soon", "'soon' cannot be read")]
    [InlineData("0s", "must be greater than zero")]
    [InlineData(null, "no value")]
    public async Task Spec0069_FR028_FR036_AConfiguredValueThatCannotBeUsed_RefusesTheStart_SayingWhy(
        string? configured, string reason) {
        var configuration = Configuration(configured is null ? [] : [("Catalog:Interval", configured)]);
        await using var provider = Provider(new Clock(), Timer("refused", "${Catalog:Interval}", static (_, _) => ValueTask.CompletedTask),
            configuration: configuration);
        var service = provider.GetServices<IHostedService>().OfType<NodeTimerService>().Single();

        var act = () => service.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage($"*'Test.refused'*{reason}*");
    }

    [Theory]
    [InlineData("${Catalog:Delay}", "-1s", "must not be negative")]
    [InlineData("${Catalog:Enabled}", "yes", "neither true nor false")]
    public async Task Spec0069_FR028_AConfiguredDelayOrSwitchThatCannotBeUsed_RefusesTheStart(
        string declared, string configured, string reason) {
        var key = declared[2..^1];
        var timer = Timer("refused.option", "5m", static (_, _) => ValueTask.CompletedTask);
        timer = key == "Catalog:Delay" ? timer with { InitialDelay = declared } : timer with { Enabled = declared };
        await using var provider = Provider(new Clock(), timer, configuration: Configuration((key, configured)));

        var act = () => provider.GetServices<IHostedService>().OfType<NodeTimerService>().Single().StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage($"*{reason}*");
    }

    [Fact]
    public async Task Spec0069_FR030_EachRun_IsASpan_AndAFailedRun_IsCounted_ByTheMethodsName() {
        using var activities = new ActivityCollector(NodeTimerTelemetry.ActivitySourceName);
        using var meters = new MeterCollector(NodeTimerTelemetry.MeterName);
        var clock = new Clock();
        var runs = new Runs();
        var timer = Timer("traced", "1m", (_, _) => {
            runs.Record(default);
            return runs.Count == 2 ? ValueTask.FromException(new TimeoutException("slow")) : ValueTask.CompletedTask;
        });
        await using (await StartAsync(clock, timer)) {
            await runs.NextAsync();
            await clock.NextWaitAsync();
            clock.Advance(TimeSpan.FromMinutes(1));
            await runs.NextAsync();
            await clock.NextWaitAsync();
        }

        var spans = activities.Activities.Where(static a => Equals(a.GetTag(NodeTimerTelemetry.NameTag), "Test.traced"))
            .ToList();
        spans.Select(static a => a.DisplayName).Should().AllBe("node timer Test.traced");
        spans.Select(static a => a.GetTag(NodeTimerTelemetry.OutcomeTag)).Should().Equal("succeeded", "failed");
        meters.Measurements.Where(static m => m.HasTag(NodeTimerTelemetry.NameTag, "Test.traced"))
            .Should().ContainSingle().Which.Should().Match<MeterCollector.Measurement>(static m =>
                m.InstrumentName == "elarion.node_timers.failed" && Equals(m.Value, 1L));
    }

    [Fact]
    public async Task AtShutdown_ARunInProgress_GetsItsTokenCancelled_AndIsAwaited() {
        var clock = new Clock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = false;
        var timer = Timer("long.run", "5m", async (_, ct) => {
            entered.SetResult();
            try {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally {
                await Task.Yield();
                ended = true;
            }
        });
        await using var provider = Provider(clock, timer);
        var service = provider.GetServices<IHostedService>().OfType<NodeTimerService>().Single();
        await service.StartAsync(Ct);
        await entered.Task.WaitAsync(Patience, Ct);

        await service.StopAsync(Ct);

        ended.Should().BeTrue();
        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue("a cancelled run at shutdown is no failure");
    }

    // Every service a run loaded with, in order.
    private sealed class PriceListLoads {
        public ConcurrentQueue<PriceListsOfARun> Services { get; } = new();
    }

    private sealed class PriceListsOfARun(PriceListLoads loads) : IPriceLists, IDisposable {
        public bool HasEnded { get; private set; }

        public Task<PriceList> LoadAsync(CancellationToken ct) {
            loads.Services.Enqueue(this);
            return Task.FromResult(new PriceList(loads.Services.Count));
        }

        public void Dispose() {
            HasEnded = true;
        }
    }

    private static NodeTimerDescriptor Timer(string name, string interval,
        Func<IServiceProvider, CancellationToken, ValueTask> run) {
        return new NodeTimerDescriptor {
            Name = "Test." + name, Interval = interval, InvokeAsync = run
        };
    }

    private static Func<IServiceProvider, CancellationToken, ValueTask> Record(Runs runs, TimeProvider clock) {
        return (_, _) => {
            runs.Record(clock.GetUtcNow());
            return ValueTask.CompletedTask;
        };
    }

    private static IConfigurationRoot Configuration(params (string Key, string Value)[] values) {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(static v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();
    }

    // What a reload of the configuration does: the value changes and the reload token fires.
    private static void Change(IConfigurationRoot configuration, string key, string value) {
        configuration[key] = value;
        configuration.Reload();
    }

    private static ServiceProvider Provider(Clock clock, NodeTimerDescriptor? timer,
        Action<IServiceCollection>? configure = null, IConfiguration? configuration = null, Logs? logs = null) {
        var services = new ServiceCollection();
        services.AddLogging(builder => {
            if (logs is not null) builder.AddProvider(logs);
        });
        services.AddSingleton(configuration ?? Configuration());
        services.AddSingleton<TimeProvider>(clock);
        if (timer is not null) services.AddSingleton(timer);
        configure?.Invoke(services);
        services.AddElarionNodeTimers();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private static async Task<Node> StartAsync(Clock clock, NodeTimerDescriptor? timer,
        Action<IServiceCollection>? configure = null, IConfiguration? configuration = null, Logs? logs = null) {
        var provider = Provider(clock, timer, configure, configuration, logs);
        var service = provider.GetServices<IHostedService>().OfType<NodeTimerService>().Single();
        await service.StartAsync(Ct);
        return new Node(provider, service);
    }

    // A node: its provider and its timer service, stopped and disposed together.
    private sealed class Node(ServiceProvider provider, NodeTimerService service) : IAsyncDisposable {
        public IServiceProvider Services => provider;

        public async ValueTask DisposeAsync() {
            await service.StopAsync(CancellationToken.None);
            await provider.DisposeAsync();
        }
    }

    // A fake clock that reports the length of every wait the service arms on it, once it is armed.
    private sealed class Clock : TimeProvider {
        private readonly FakeTimeProvider _inner = new(new DateTimeOffset(2026, 12, 18, 8, 0, 0, TimeSpan.Zero));
        private readonly Channel<TimeSpan> _waits = new();

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => _inner.LocalTimeZone;

        public override DateTimeOffset GetUtcNow() {
            return _inner.GetUtcNow();
        }

        public override long GetTimestamp() {
            return _inner.GetTimestamp();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
            var timer = _inner.CreateTimer(callback, state, dueTime, period);
            _waits.Write(dueTime);
            return timer;
        }

        public void Advance(TimeSpan by) {
            _inner.Advance(by);
        }

        public Task<TimeSpan> NextWaitAsync() {
            return _waits.ReadAsync();
        }
    }

    private sealed class Runs {
        private readonly Channel<DateTimeOffset> _runs = new();
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Record(DateTimeOffset at) {
            Interlocked.Increment(ref _count);
            _runs.Write(at);
        }

        public Task<DateTimeOffset> NextAsync() {
            return _runs.ReadAsync();
        }
    }

    private sealed class Channel<T> {
        private readonly System.Threading.Channels.Channel<T> _inner = System.Threading.Channels.Channel.CreateUnbounded<T>();

        public void Write(T value) {
            _inner.Writer.TryWrite(value);
        }

        public async Task<T> ReadAsync() {
            return await _inner.Reader.ReadAsync(Ct).AsTask().WaitAsync(Patience, Ct);
        }
    }

    private sealed class ScopeProbe {
        public Guid Id { get; } = Guid.CreateVersion7();
    }

    private sealed class Logs : ILoggerProvider {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception)> Entries => _entries.ToArray();

        public ILogger CreateLogger(string categoryName) {
            return new Logger(this);
        }

        public void Dispose() {
        }

        private sealed class Logger(Logs owner) : ILogger {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) {
                return true;
            }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) {
                owner._entries.Enqueue((logLevel, formatter(state, exception), exception));
            }
        }
    }
}
