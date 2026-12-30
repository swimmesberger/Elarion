using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Abstractions.Messaging;
using Elarion.Messaging;
using Elarion.Messaging.InMemory;
using Elarion.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Messaging;

/// <summary>
/// Telemetry regression tests for the event/messaging subsystem: publish/consume spans, bounded metrics,
/// and the publish-time trace context surviving the commit boundary into after-commit consumers.
/// </summary>
public sealed class EventTelemetryTests {
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    private sealed record TelemetryDomainEvent(string Value) : IDomainEvent;

    private sealed record TelemetryIntegrationEvent(string Value) : IIntegrationEvent;

    [Fact]
    public async Task DomainPublish_EmitsPublishSpanAndConsumerMetrics() {
        using var activities = new ActivityCollector(EventTelemetry.ActivitySourceName);
        using var meters = new MeterCollector(EventTelemetry.MeterName);
        using var cts = new CancellationTokenSource(WaitTimeout);
        await using var provider = BuildProvider(Subscriber<TelemetryDomainEvent>(EventPlane.Domain));

        using var scope = provider.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IDomainEventBus>();
        await bus.PublishAsync(new TelemetryDomainEvent("x"), cts.Token);

        var publish = activities.Activities.Should()
            .ContainSingle(activity => activity.OperationName == "publish TelemetryDomainEvent").Subject;
        publish.GetTag("messaging.event.plane").Should().Be("domain");
        publish.GetTag("messaging.subscriber.count").Should().Be(1);

        meters.Measurements.Should().Contain(m =>
            m.InstrumentName == "messaging.event.publish.count" &&
            m.HasTag("messaging.event.type", "TelemetryDomainEvent") &&
            m.HasTag("messaging.event.plane", "domain"));
        meters.Measurements.Should().Contain(m =>
            m.InstrumentName == "messaging.consumer.invocation.count" &&
            m.HasTag("messaging.event.type", "TelemetryDomainEvent") &&
            m.HasTag("messaging.consumer.outcome", "ok"));
    }

    [Fact]
    public async Task DomainPublish_ConsumerFailure_MarksSpanErrored() {
        using var activities = new ActivityCollector(EventTelemetry.ActivitySourceName);
        using var meters = new MeterCollector(EventTelemetry.MeterName);
        using var cts = new CancellationTokenSource(WaitTimeout);
        await using var provider = BuildProvider(Throwing<TelemetryDomainEvent>(EventPlane.Domain));

        using var scope = provider.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IDomainEventBus>();
        var act = async () => await bus.PublishAsync(new TelemetryDomainEvent("x"), cts.Token);
        await act.Should().ThrowAsync<InvalidOperationException>();

        var publish = activities.Activities.Should()
            .ContainSingle(activity => activity.OperationName == "publish TelemetryDomainEvent").Subject;
        publish.Status.Should().Be(ActivityStatusCode.Error);
        publish.Events.Should().Contain(e => e.Name == "exception");

        meters.Measurements.Should().Contain(m =>
            m.InstrumentName == "messaging.consumer.invocation.count" &&
            m.HasTag("messaging.event.type", "TelemetryDomainEvent") &&
            m.HasTag("messaging.consumer.outcome", "exception"));
    }

    [Fact]
    public async Task IntegrationEvent_ConsumeSpan_IsParentedToPublishTrace() {
        using var activities = new ActivityCollector(EventTelemetry.ActivitySourceName);
        using var cts = new CancellationTokenSource(WaitTimeout);
        await using var provider = BuildProvider(Subscriber<TelemetryIntegrationEvent>(EventPlane.Integration));

        var pump = provider.GetServices<IHostedService>().Single();
        await pump.StartAsync(cts.Token);

        using var publisherActivity = new Activity("command").Start();
        using (var scope = provider.CreateScope()) {
            var bus = scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>();
            await bus.PublishAsync(new TelemetryIntegrationEvent("y"), cts.Token);
        }

        await provider.GetRequiredService<Recorder>().WaitForAsync(1, cts.Token);
        await pump.StopAsync(cts.Token);

        var consume = activities.Activities.Should()
            .ContainSingle(activity => activity.OperationName == "consume TelemetryIntegrationEvent").Subject;
        consume.TraceId.Should().Be(publisherActivity.TraceId);
        consume.ParentSpanId.Should().Be(publisherActivity.SpanId);
        consume.GetTag("messaging.event.plane").Should().Be("integration");
        consume.GetTag("messaging.correlation_id").Should().NotBeNull();
    }

    [Fact]
    public async Task IntegrationConsumer_RunsInThePublishersTrace_AlsoWithoutAListener() {
        using var cts = new CancellationTokenSource(WaitTimeout);
        var trace = new TaskCompletionSource<ActivityTraceId?>();
        await using var provider = BuildProvider(Subscriber<TelemetryIntegrationEvent>(EventPlane.Integration) with {
            InvokeAsync = (_, _, _, _) => {
                trace.TrySetResult(Activity.Current?.TraceId);
                return ValueTask.CompletedTask;
            }
        });
        var pump = provider.GetServices<IHostedService>().Single();
        await pump.StartAsync(cts.Token);

        using var publisher = new Activity("command").Start();
        using (var scope = provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>()
                .PublishAsync(new TelemetryIntegrationEvent("y"), cts.Token);

        (await trace.Task.WaitAsync(cts.Token)).Should().Be(publisher.TraceId);
        await pump.StopAsync(cts.Token);
    }

    private static ServiceProvider BuildProvider(params EventSubscriptionDescriptor[] descriptors) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Recorder>();
        foreach (var descriptor in descriptors) services.AddSingleton(descriptor);

        services.AddElarionDomainEventBus();
        services.AddElarionInMemoryIntegrationEventBus();
        return services.BuildServiceProvider();
    }

    private static EventSubscriptionDescriptor Subscriber<TEvent>(EventPlane plane) {
        return new EventSubscriptionDescriptor {
            ConsumerId = $"subscriber:{typeof(TEvent).FullName}:{plane}",
            EventType = typeof(TEvent),
            Plane = plane,
            ServiceType = typeof(Recorder),
            InvokeAsync = (sp, _, _, _) => {
                sp.GetRequiredService<Recorder>().Add();
                return ValueTask.CompletedTask;
            }
        };
    }

    private static EventSubscriptionDescriptor Throwing<TEvent>(EventPlane plane) {
        return new EventSubscriptionDescriptor {
            ConsumerId = $"throwing:{typeof(TEvent).FullName}:{plane}",
            EventType = typeof(TEvent),
            Plane = plane,
            ServiceType = typeof(Recorder),
            InvokeAsync = (_, _, _, _) => throw new InvalidOperationException("boom")
        };
    }

    private sealed class Recorder {
        private readonly SemaphoreSlim _signal = new(0);

        public void Add() {
            _signal.Release();
        }

        public async Task WaitForAsync(int count, CancellationToken ct) {
            for (var i = 0; i < count; i++) await _signal.WaitAsync(ct);
        }
    }
}
