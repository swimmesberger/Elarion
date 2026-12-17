using AwesomeAssertions;
using Elarion.Abstractions.Messaging;
using Elarion.Messaging.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Messaging;

/// <summary>
/// Behavioural tests for the in-memory integration-event buffer inside a transaction an EF Core context runs itself:
/// savepoint awareness (C4), the undelivered-on-scope-end warning (H3), idempotent registration (M5), the synchronous-flush drop
/// policy (M6), and the pump's continue-on-processing-failure guarantee (M7).
/// </summary>
public sealed class EventDispatchScopeTests {
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task RollbackToSavepoint_DropsOnlyEventsBufferedAfterTheSavepoint() {
        using var cts = new CancellationTokenSource(WaitTimeout);
        var recorder = new EventRecorder();
        await using var provider = BuildProvider(recorder, Subscriber("consumed"));

        var pump = provider.GetServices<IHostedService>().OfType<EventDispatchPump>().Single();
        await pump.StartAsync(cts.Token);

        using (var scope = provider.CreateScope()) {
            var bus = scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>();
            var dispatch = scope.ServiceProvider.GetRequiredService<EventDispatchScope>();

            dispatch.ContextTransactionStarted();
            await bus.PublishAsync(new SampleIntegrationEvent("before"), cts.Token);
            dispatch.PushSavepoint();
            await bus.PublishAsync(new SampleIntegrationEvent("after"), cts.Token);

            // The idempotency decorator rolls a failed command back to its savepoint yet still commits the
            // outer transaction to persist the failure record: only pre-savepoint events must survive.
            dispatch.RollbackToSavepoint();
            await dispatch.ContextTransactionCommittedAsync();
        }

        await recorder.WaitForAsync(1, cts.Token);
        recorder.Items.Should().Equal("consumed:before");

        await pump.StopAsync(cts.Token);
    }

    [Fact]
    public async Task ReleaseSavepoint_KeepsPostSavepointEventsForDelivery() {
        using var cts = new CancellationTokenSource(WaitTimeout);
        var recorder = new EventRecorder();
        await using var provider = BuildProvider(recorder, Subscriber("consumed"));

        var pump = provider.GetServices<IHostedService>().OfType<EventDispatchPump>().Single();
        await pump.StartAsync(cts.Token);

        using (var scope = provider.CreateScope()) {
            var bus = scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>();
            var dispatch = scope.ServiceProvider.GetRequiredService<EventDispatchScope>();

            dispatch.ContextTransactionStarted();
            await bus.PublishAsync(new SampleIntegrationEvent("before"), cts.Token);
            dispatch.PushSavepoint();
            await bus.PublishAsync(new SampleIntegrationEvent("after"), cts.Token);
            dispatch.ReleaseSavepoint();
            await dispatch.ContextTransactionCommittedAsync();
        }

        await recorder.WaitForAsync(2, cts.Token);
        recorder.Items.Should().BeEquivalentTo("consumed:before", "consumed:after");

        await pump.StopAsync(cts.Token);
    }

    [Fact]
    public async Task Dispose_InsideATransactionThatNeverEnded_LogsWarningNamingEventsAndCount() {
        using var provider = BuildProvider(new EventRecorder());
        var pump = provider.GetRequiredService<EventDispatchPump>();
        var logger = new RecordingLogger<EventDispatchScope>();
        var scope = new EventDispatchScope(pump, logger);
        scope.ContextTransactionStarted();
        await scope.PublishAsync(Envelope("x"), TestContext.Current.CancellationToken);

        scope.Dispose();

        var warning = logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Which;
        warning.Message.Should().Contain(nameof(SampleIntegrationEvent));
        warning.Message.Should().Contain("dropped without delivery");
    }

    [Fact]
    public async Task Dispose_AfterTheTransactionCommitted_DoesNotWarn() {
        using var provider = BuildProvider(new EventRecorder());
        var pump = provider.GetRequiredService<EventDispatchPump>();
        var logger = new RecordingLogger<EventDispatchScope>();
        var scope = new EventDispatchScope(pump, logger);
        scope.ContextTransactionStarted();
        await scope.PublishAsync(Envelope("x"), TestContext.Current.CancellationToken);

        await scope.ContextTransactionCommittedAsync();
        scope.Dispose();

        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Dispose_WithEventsHeldAfterAnEarlierCommit_StillWarns() {
        using var provider = BuildProvider(new EventRecorder());
        var pump = provider.GetRequiredService<EventDispatchPump>();
        var logger = new RecordingLogger<EventDispatchScope>();
        var scope = new EventDispatchScope(pump, logger);
        var ct = TestContext.Current.CancellationToken;

        // A first transaction commits and flushes; a second one is still open when the scope ends, so its event is
        // dropped — the earlier flush must not suppress the warning.
        scope.ContextTransactionStarted();
        await scope.PublishAsync(Envelope("committed"), ct);
        await scope.ContextTransactionCommittedAsync();
        scope.ContextTransactionStarted();
        await scope.PublishAsync(Envelope("dropped"), ct);

        scope.Dispose();

        var warning = logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Which;
        warning.Message.Should().Contain(nameof(SampleIntegrationEvent));
        warning.Message.Should().Contain("dropped without delivery");
    }

    [Fact]
    public void AddElarionInMemoryIntegrationEventBus_CalledTwice_RegistersSinglePumpHostedService() {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddElarionInMemoryIntegrationEventBus();
        services.AddElarionInMemoryIntegrationEventBus();

        using var provider = services.BuildServiceProvider();
        var pumps = provider.GetServices<IHostedService>().OfType<EventDispatchPump>().ToList();
        pumps.Should().HaveCount(1);
    }

    [Fact]
    public void AddElarionInMemoryIntegrationEventBus_CalledTwice_RegistersEachInterceptorOnce() {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddElarionInMemoryIntegrationEventBus();
        services.AddElarionInMemoryIntegrationEventBus();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var interceptors = scope.ServiceProvider
            .GetServices<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>()
            .ToList();

        interceptors.Should().ContainSingle(i => i is EventDispatchTransactionInterceptor);
    }

    [Fact]
    public async Task FlushSynchronously_WhenChannelIsFull_DropsWithErrorLogInsteadOfBlocking() {
        var logger = new RecordingLogger<EventDispatchPump>();
        var options = new EventBusOptions { DeliveryChannelCapacity = 1 };
        using var provider = BuildProvider(new EventRecorder(), options: options, pumpLogger: logger);
        var pump = provider.GetRequiredService<EventDispatchPump>();

        var scope = new EventDispatchScope(pump, new RecordingLogger<EventDispatchScope>());
        // Two events into a capacity-1 channel with no reader running: the first fits, the second overflows.
        scope.ContextTransactionStarted();
        await scope.PublishAsync(Envelope("a"), TestContext.Current.CancellationToken);
        await scope.PublishAsync(Envelope("b"), TestContext.Current.CancellationToken);

        // Must return without blocking the (synchronous) commit thread.
        scope.ContextTransactionCommitted();

        logger.Entries.Should().Contain(e =>
            e.Level == LogLevel.Error && e.Message.Contains("Dropped integration event"));
    }

    [Fact]
    public async Task ContextTransactionCommitted_WithTheCallersTokenCancelled_StillDeliversTheEvent() {
        using var cts = new CancellationTokenSource(WaitTimeout);
        var recorder = new EventRecorder();
        await using var provider = BuildProvider(recorder, Subscriber("consumed"));
        var pump = provider.GetServices<IHostedService>().OfType<EventDispatchPump>().Single();
        await pump.StartAsync(cts.Token);

        using (var scope = provider.CreateScope()) {
            var dispatch = scope.ServiceProvider.GetRequiredService<EventDispatchScope>();
            var interceptor = new EventDispatchTransactionInterceptor(dispatch);
            dispatch.ContextTransactionStarted();
            await dispatch.PublishAsync(Envelope("committed"), cts.Token);

            // The client disconnects right after the commit: the token is cancelled, the transaction is durable.
            await interceptor.TransactionCommittedAsync(null!, null!, new CancellationToken(canceled: true));
        }

        await recorder.WaitForAsync(1, cts.Token);
        recorder.Items.Should().Equal("consumed:committed");

        await pump.StopAsync(cts.Token);
    }

    [Fact]
    public async Task CommittedHandOver_WhenTheChannelIsFullAndThePumpStopped_DropsWithErrorLogInsteadOfHanging() {
        using var cts = new CancellationTokenSource(WaitTimeout);
        var logger = new RecordingLogger<EventDispatchPump>();
        var options = new EventBusOptions { DeliveryChannelCapacity = 1 };
        await using var provider = BuildProvider(new EventRecorder(), options: options, pumpLogger: logger);
        var pump = provider.GetRequiredService<EventDispatchPump>();
        // Host shutdown: the pump stopped, so nothing will make room in the channel again.
        await pump.StartAsync(cts.Token);
        await pump.StopAsync(cts.Token);

        var scope = new EventDispatchScope(pump, new RecordingLogger<EventDispatchScope>());
        scope.ContextTransactionStarted();
        await scope.PublishAsync(Envelope("fits"), cts.Token);
        await scope.PublishAsync(Envelope("overflows"), cts.Token);

        await scope.ContextTransactionCommittedAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), cts.Token);

        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error).Which.Message.Should()
            .Contain("after its transaction committed").And.Contain(nameof(SampleIntegrationEvent));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConsumerThatOverfillsTheChannel_HasEveryEventDelivered_AndLaterEventsStillFlow(bool inTransaction) {
        using var cts = new CancellationTokenSource(WaitTimeout);
        var recorder = new EventRecorder();
        var options = new EventBusOptions { DeliveryChannelCapacity = 2 };
        await using var provider = BuildProvider(recorder, Republishing(4, inTransaction), options);
        var pump = provider.GetRequiredService<EventDispatchPump>();
        await pump.StartAsync(cts.Token);

        // The consumer of "parent" hands over four events into a channel of two: it must not wait for the pump,
        // which is waiting for it.
        await PublishAsync(provider, "parent", cts.Token);
        await recorder.WaitForAsync(5, cts.Token);
        await PublishAsync(provider, "later", cts.Token);
        await recorder.WaitForAsync(1, cts.Token);

        recorder.Items.Should().BeEquivalentTo("parent", "child", "child", "child", "child", "later");
        await pump.StopAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
    }

    [Fact]
    public async Task StoppingThePump_ReleasesAWaitingHandOverAtOnce_EvenWhileAConsumerStillRuns() {
        using var cts = new CancellationTokenSource(WaitTimeout);
        var recorder = new EventRecorder();
        var logger = new RecordingLogger<EventDispatchPump>();
        var stuck = new StuckConsumer();
        var options = new EventBusOptions {
            DeliveryChannelCapacity = 1, DeliveryChannelWaitTimeout = Timeout.InfiniteTimeSpan
        };
        await using var provider = BuildProvider(recorder, stuck.Descriptor, options, logger);
        var pump = provider.GetRequiredService<EventDispatchPump>();
        await pump.StartAsync(cts.Token);
        var handOver = await FillAndWaitAsync(provider, pump, stuck, cts.Token);

        // The consumer ignores its token: stopping must not wait for the read loop to end before releasing the commit.
        var stop = pump.StopAsync(CancellationToken.None);
        await handOver.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);

        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error).Which.Message.Should()
            .Contain(nameof(SampleIntegrationEvent)).And.Contain("stopping");
        stuck.Release();
        await stop.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
    }

    [Fact]
    public async Task AHandOverBehindAStuckConsumer_IsDroppedWithErrorLogAfterTheWaitTimeout() {
        using var cts = new CancellationTokenSource(WaitTimeout);
        var logger = new RecordingLogger<EventDispatchPump>();
        var stuck = new StuckConsumer();
        var options = new EventBusOptions {
            DeliveryChannelCapacity = 1, DeliveryChannelWaitTimeout = TimeSpan.FromMilliseconds(200)
        };
        await using var provider = BuildProvider(new EventRecorder(), stuck.Descriptor, options, logger);
        var pump = provider.GetRequiredService<EventDispatchPump>();
        await pump.StartAsync(cts.Token);

        var handOver = await FillAndWaitAsync(provider, pump, stuck, cts.Token);
        await handOver.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);

        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error).Which.Message.Should()
            .Contain(nameof(SampleIntegrationEvent)).And.Contain("stayed full");
        stuck.Release();
        await pump.StopAsync(cts.Token);
    }

    // Blocks the pump in a consumer, fills the channel's one slot, and starts a committed hand-over that has to wait.
    private static async Task<Task> FillAndWaitAsync(
        ServiceProvider provider, EventDispatchPump pump, StuckConsumer stuck, CancellationToken ct) {
        await pump.EnqueueAsync(Envelope("stuck"), ct);
        await stuck.Running.WaitAsync(ct);
        await pump.EnqueueAsync(Envelope("fills the channel"), ct);

        var scope = new EventDispatchScope(pump, provider.GetRequiredService<ILogger<EventDispatchScope>>());
        scope.ContextTransactionStarted();
        await scope.PublishAsync(Envelope("waits"), ct);
        var handOver = scope.ContextTransactionCommittedAsync().AsTask();
        handOver.IsCompleted.Should().BeFalse("the channel is full and its only reader is stuck");
        return handOver;
    }

    private static async Task PublishAsync(IServiceProvider provider, string value, CancellationToken ct) {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>()
            .PublishAsync(new SampleIntegrationEvent(value), ct);
    }

    // Records every event; the consumer of "parent" publishes `count` "child" events, in a transaction or outside one.
    private static EventSubscriptionDescriptor Republishing(int count, bool inTransaction) {
        return new EventSubscriptionDescriptor {
            EventType = typeof(SampleIntegrationEvent),
            Plane = EventPlane.Integration,
            ServiceType = typeof(EventRecorder),
            Order = 0,
            InvokeAsync = async (sp, evt, _, ct) => {
                var value = ((SampleIntegrationEvent)evt).Value;
                sp.GetRequiredService<EventRecorder>().Add(value);
                if (value != "parent") return;

                var dispatch = sp.GetRequiredService<EventDispatchScope>();
                var bus = sp.GetRequiredService<IIntegrationEventBus>();
                if (inTransaction) dispatch.ContextTransactionStarted();
                for (var i = 0; i < count; i++) await bus.PublishAsync(new SampleIntegrationEvent("child"), ct);
                if (inTransaction) await dispatch.ContextTransactionCommittedAsync();
            }
        };
    }

    // A consumer that blocks on "stuck" until released, ignoring its token, as a hung consumer would.
    private sealed class StuckConsumer {
        private readonly TaskCompletionSource _running = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Running => _running.Task;

        public EventSubscriptionDescriptor Descriptor => new() {
            EventType = typeof(SampleIntegrationEvent),
            Plane = EventPlane.Integration,
            ServiceType = typeof(StuckConsumer),
            Order = 0,
            InvokeAsync = async (_, evt, _, _) => {
                if (((SampleIntegrationEvent)evt).Value != "stuck") return;

                _running.TrySetResult();
                await _release.Task;
            }
        };

        public void Release() {
            _release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(null, 5000)]
    [InlineData("00:00:00.250", 250)]
    public void TheConfigurationOverload_ReadsTheDeliveryChannelWaitTimeout(string? value, int expectedMilliseconds) {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["EventBus:DeliveryChannelWaitTimeout"] = value })
            .Build();
        var services = new ServiceCollection();

        services.AddElarionInMemoryIntegrationEventBus(configuration);

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<EventBusOptions>().DeliveryChannelWaitTimeout.Should()
            .Be(TimeSpan.FromMilliseconds(expectedMilliseconds));
    }

    [Fact]
    public async Task Pump_WhenScopeFactoryThrows_LogsAndKeepsDeliveringLaterEvents() {
        using var cts = new CancellationTokenSource(WaitTimeout);
        var recorder = new EventRecorder();
        var pumpLogger = new RecordingLogger<EventDispatchPump>();
        var factory = new TogglingScopeFactory(recorder);
        // Drive the pump directly with a scope factory whose CreateScope can be made to throw — a failure the
        // per-consumer try/catch does NOT cover (it happens before any consumer runs). The loop must log and
        // survive to deliver later events instead of exiting for the process lifetime.
        var registry = new Elarion.Messaging.EventSubscriptionRegistry([SubscriberDescriptor("consumed")]);
        var pump = new EventDispatchPump(registry, factory, new EventBusOptions(), pumpLogger);

        await pump.StartAsync(cts.Token);

        factory.Fail = true;
        await pump.EnqueueAsync(Envelope("first"), cts.Token);
        await WaitUntilAsync(() => pumpLogger.Entries.Any(e => e.Level == LogLevel.Error), cts.Token);

        factory.Fail = false;
        await pump.EnqueueAsync(Envelope("second"), cts.Token);

        await recorder.WaitForAsync(1, cts.Token);
        recorder.Items.Should().Equal("consumed:second");
        pumpLogger.Entries.Should().Contain(e => e.Level == LogLevel.Error);

        await pump.StopAsync(cts.Token);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct) {
        while (!condition()) {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(10, ct);
        }
    }

    private static EventEnvelope Envelope(string value) {
        var evt = new SampleIntegrationEvent(value);
        return new EventEnvelope(evt, typeof(SampleIntegrationEvent), new TestEventContext(evt));
    }

    private static ServiceProvider BuildProvider(
        EventRecorder recorder,
        EventSubscriptionDescriptor? descriptor = null,
        EventBusOptions? options = null,
        ILogger<EventDispatchPump>? pumpLogger = null,
        Action<IServiceCollection>? configure = null) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(recorder);
        if (descriptor is not null) services.AddSingleton(descriptor);

        services.AddElarionInMemoryIntegrationEventBus(options);
        if (pumpLogger is not null) services.AddSingleton(pumpLogger);

        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static EventSubscriptionDescriptor Subscriber(string label) {
        return new EventSubscriptionDescriptor {
            EventType = typeof(SampleIntegrationEvent),
            Plane = EventPlane.Integration,
            ServiceType = typeof(EventRecorder),
            Order = 0,
            InvokeAsync = (sp, evt, _, _) => {
                sp.GetRequiredService<EventRecorder>().Add($"{label}:{((SampleIntegrationEvent)evt).Value}");
                return ValueTask.CompletedTask;
            }
        };
    }

    private sealed record SampleIntegrationEvent(string Value) : IIntegrationEvent;

    private sealed class TestEventContext(SampleIntegrationEvent message) : IEventContext {
        public Guid CorrelationId { get; } = Guid.NewGuid();
        public Guid? MessageId { get; } = Guid.NewGuid();
        public EventPlane Plane => EventPlane.Integration;
        public object Message => message;
    }

    private static EventSubscriptionDescriptor SubscriberDescriptor(string label) {
        return new EventSubscriptionDescriptor {
            EventType = typeof(SampleIntegrationEvent),
            Plane = EventPlane.Integration,
            ServiceType = typeof(EventRecorder),
            Order = 0,
            InvokeAsync = (sp, evt, _, _) => {
                var recorder = (EventRecorder)sp.GetService(typeof(EventRecorder))!;
                recorder.Add($"{label}:{((SampleIntegrationEvent)evt).Value}");
                return ValueTask.CompletedTask;
            }
        };
    }

    private sealed class TogglingScopeFactory(EventRecorder recorder) : IServiceScopeFactory {
        public volatile bool Fail;

        public IServiceScope CreateScope() {
            if (Fail) throw new InvalidOperationException("scope factory boom");

            return new Scope(recorder);
        }

        private sealed class Scope(EventRecorder recorder) : IServiceScope, IServiceProvider {
            public IServiceProvider ServiceProvider => this;

            public object? GetService(Type serviceType) {
                return serviceType == typeof(EventRecorder) ? recorder : null;
            }

            public void Dispose() {
            }
        }
    }

    private sealed class EventRecorder {
        private readonly object _gate = new();
        private readonly List<string> _items = [];
        private readonly SemaphoreSlim _signal = new(0);

        public IReadOnlyList<string> Items {
            get {
                lock (_gate) {
                    return _items.ToArray();
                }
            }
        }

        public void Add(string item) {
            lock (_gate) {
                _items.Add(item);
            }

            _signal.Release();
        }

        public async Task WaitForAsync(int count, CancellationToken ct) {
            for (var i = 0; i < count; i++) await _signal.WaitAsync(ct);
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T> {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries {
            get {
                lock (_entries) {
                    return _entries.ToArray();
                }
            }
        }

        public IDisposable BeginScope<TState>(TState state) where TState : notnull {
            return NullScope.Instance;
        }

        public bool IsEnabled(LogLevel logLevel) {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) {
            lock (_entries) {
                _entries.Add((logLevel, formatter(state, exception)));
            }
        }

        private sealed class NullScope : IDisposable {
            public static readonly NullScope Instance = new();

            public void Dispose() {
            }
        }
    }
}
