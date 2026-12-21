using AwesomeAssertions;
using Elarion.Abstractions.Messaging;
using Elarion.Messaging;
using Elarion.Messaging.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Messaging;

/// <summary>
/// A domain consumer that (transitively) re-publishes its own event recurses inline, since Plane A
/// dispatches consumers on the caller's stack. Without a depth guard a publish cycle overflows the stack
/// (an unhandleable crash); the bus must fail the publish with a clear exception instead.
/// </summary>
public sealed class DomainEventReentrancyTests {
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task PublishAsync_SelfRepublishingConsumer_FailsWithInvalidOperationRatherThanStackOverflow() {
        using var cts = new CancellationTokenSource(WaitTimeout);
        await using var provider = BuildProvider(RepublishingSubscriber(typeof(SelfEvent)));

        using var scope = provider.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IDomainEventBus>();

        var act = async () => await bus.PublishAsync(new SelfEvent(), cts.Token);

        var ex = (await act.Should().ThrowAsync<InvalidOperationException>()).Which;
        ex.Message.Should().Contain(nameof(SelfEvent));
        ex.Message.Should().Contain("re-entrancy depth");
    }

    [Fact]
    public async Task PublishAsync_BoundedNesting_UnderLimit_Succeeds() {
        using var cts = new CancellationTokenSource(WaitTimeout);
        var recorder = new Counter();
        await using var provider = BuildProvider(BoundedSubscriber<SelfEvent>(recorder, 5));

        using var scope = provider.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IDomainEventBus>();

        await bus.PublishAsync(new SelfEvent(), cts.Token);

        // Depth 5 (< limit of 32) completes cleanly.
        recorder.Value.Should().Be(5);
    }

    [Theory]
    [InlineData(32, false)]
    [InlineData(33, true)]
    public async Task Spec0088_FR025_APublishNestedMoreThan32DeepInOneScope_Throws(int depth, bool throws) {
        using var cts = new CancellationTokenSource(WaitTimeout);
        var recorder = new Counter();
        await using var provider = BuildProvider(BoundedSubscriber<SelfEvent>(recorder, depth));
        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IDomainEventBus>();

        var act = async () => await bus.PublishAsync(new SelfEvent(), cts.Token);

        if (throws)
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*re-entrancy depth of 32*");
        else
            await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Spec0088_FR025_AfterAPublishThatThrew_TheNextPublishOfTheScopeStartsAtTheTop() {
        using var cts = new CancellationTokenSource(WaitTimeout);
        var recorder = new Counter();
        await using var provider = BuildProvider(
            RepublishingSubscriber(typeof(SelfEvent)), BoundedSubscriber<OtherEvent>(recorder, 32));
        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IDomainEventBus>();
        var cycle = async () => await bus.PublishAsync(new SelfEvent(), cts.Token);
        await cycle.Should().ThrowAsync<InvalidOperationException>();

        await bus.PublishAsync(new OtherEvent(), cts.Token);

        recorder.Value.Should().Be(32);
    }

    [Fact]
    public async Task Spec0088_FR025_APublishFromATaskTheDeepestConsumerStarted_RunsOnceThePublishReturned() {
        // On the execution flow the task inherited the depth of the consumer that started it, and its publish counted on
        // from there. The depth is the scope's now, and it is back at the top once the publish returned.
        using var cts = new CancellationTokenSource(WaitTimeout);
        var recorder = new Counter();
        var other = new Counter();
        var release = new TaskCompletionSource();
        Task? started = null;
        var deepest = new EventSubscriptionDescriptor {
            EventType = typeof(SelfEvent),
            Plane = EventPlane.Domain,
            ServiceType = typeof(SelfEvent),
            Order = 0,
            InvokeAsync = async (sp, evt, _, ct) => {
                var bus = sp.GetRequiredService<IDomainEventBus>();
                if (recorder.Increment() < 32) {
                    await bus.PublishAsync((SelfEvent)evt, ct).ConfigureAwait(false);
                    return;
                }

                started = Task.Run(async () => {
                    await release.Task.ConfigureAwait(false);
                    await bus.PublishAsync(new OtherEvent(), cts.Token).ConfigureAwait(false);
                }, cts.Token);
            }
        };
        await using var provider = BuildProvider(deepest, BoundedSubscriber<OtherEvent>(other, 1));
        await using var scope = provider.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<IDomainEventBus>().PublishAsync(new SelfEvent(), cts.Token);
        release.SetResult();
        await started!;

        recorder.Value.Should().Be(32);
        other.Value.Should().Be(1);
    }

    private static ServiceProvider BuildProvider(params EventSubscriptionDescriptor[] descriptors) {
        var services = new ServiceCollection();
        services.AddLogging();
        foreach (var descriptor in descriptors)
            services.AddSingleton(descriptor);
        services.AddElarionDomainEventBus();
        services.AddElarionInMemoryIntegrationEventBus();
        return services.BuildServiceProvider();
    }

    private static EventSubscriptionDescriptor RepublishingSubscriber(Type eventType) {
        return new EventSubscriptionDescriptor {
            EventType = eventType,
            Plane = EventPlane.Domain,
            ServiceType = typeof(SelfEvent),
            Order = 0,
            InvokeAsync = async (sp, evt, _, ct) => {
                var bus = sp.GetRequiredService<IDomainEventBus>();
                await bus.PublishAsync((SelfEvent)evt, ct).ConfigureAwait(false);
            }
        };
    }

    private static EventSubscriptionDescriptor BoundedSubscriber<TEvent>(Counter counter, int maxDepth)
        where TEvent : IDomainEvent {
        return new EventSubscriptionDescriptor {
            EventType = typeof(TEvent),
            Plane = EventPlane.Domain,
            ServiceType = typeof(TEvent),
            Order = 0,
            InvokeAsync = async (sp, evt, _, ct) => {
                if (counter.Increment() >= maxDepth) return;

                var bus = sp.GetRequiredService<IDomainEventBus>();
                await bus.PublishAsync((TEvent)evt, ct).ConfigureAwait(false);
            }
        };
    }

    private sealed record SelfEvent : IDomainEvent;

    private sealed record OtherEvent : IDomainEvent;

    private sealed class Counter {
        private int _value;
        public int Value => _value;

        public int Increment() {
            return Interlocked.Increment(ref _value);
        }
    }
}
