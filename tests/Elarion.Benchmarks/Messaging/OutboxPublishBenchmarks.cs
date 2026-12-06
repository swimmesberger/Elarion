using System.Diagnostics;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Serialization;
using Elarion.Messaging.Outbox;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Benchmarks.Messaging;

/// <summary>
/// Measures the request-path work of publishing an outbox event, up to the store's append on the SQL session.
/// <c>LegacySingleRow</c> is the previous message-only shape; <c>TargetGrouped</c> is the production
/// target-group envelope path. PostgreSQL I/O is deliberately excluded: the benchmark isolates the
/// framework CPU/allocation delta while integration tests cover the table, the append and the claim path.
///
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*OutboxPublish*"
/// </summary>
[MemoryDiagnoser]
public class OutboxPublishBenchmarks {
    [Params(1, 3, 10, 30)] public int ConsumerCount { get; set; }

    private readonly OutboxBenchmarkEvent _event = new(7, "alice");
    private CapturingStore _legacyStore = null!;
    private CapturingStore _targetGroupedStore = null!;
    private OutboxIntegrationEventBus _targetGroupedBus = null!;
    private IElarionJsonSerialization _json = null!;

    [GlobalSetup]
    public void Setup() {
        _json = new ServiceCollection()
            .ConfigureElarionJson(options => options.EnableReflectionFallback = true)
            .BuildServiceProvider()
            .GetRequiredService<IElarionJsonSerialization>();
        _legacyStore = new CapturingStore();
        _targetGroupedStore = new CapturingStore();

        var descriptors = Enumerable.Range(0, ConsumerCount)
            .Select(index => Descriptor($"consumer-{index}"))
            .ToArray();
        _targetGroupedBus = new OutboxIntegrationEventBus(
            _targetGroupedStore,
            new OutboxConsumerCatalog(descriptors),
            EmptyProvider.Instance,
            new OutboxOptions(),
            _json,
            TimeProvider.System);
    }

    // The row type is internal to the outbox package, so the arms return it as object.
    [Benchmark(Baseline = true)]
    public async ValueTask<object> LegacySingleRow() {
        var id = Guid.CreateVersion7();
        var message = new OutboxMessage {
            Id = id,
            MessageId = id,
            OccurredOnUtc = TimeProvider.System.GetUtcNow(),
            EventType = typeof(OutboxBenchmarkEvent).FullName!,
            Payload = JsonSerializer.Serialize(_event, _json.Options),
            CorrelationId = Guid.CreateVersion7(),
            TraceParent = Activity.Current?.Id
        };
        await _legacyStore.AppendAsync(message, CancellationToken.None);
        return message;
    }

    [Benchmark]
    public async ValueTask<object> TargetGrouped() {
        await _targetGroupedBus.PublishAsync(_event);
        return _targetGroupedStore.Last!;
    }

    private static EventSubscriptionDescriptor Descriptor(string consumerId) {
        return new EventSubscriptionDescriptor {
            ConsumerId = consumerId,
            EventType = typeof(OutboxBenchmarkEvent),
            Plane = EventPlane.Integration,
            ServiceType = typeof(OutboxPublishBenchmarks),
            InvokeAsync = static (_, _, _, _) => ValueTask.CompletedTask
        };
    }
}

/// <summary>
/// Isolates the descriptor discovery optimization: the former LINQ scan/sort/validation ran on every
/// publish, while the catalog arm is the production dictionary lookup built once at startup.
/// </summary>
[MemoryDiagnoser]
public class OutboxConsumerLookupBenchmarks {
    [Params(16, 128)] public int DescriptorCount { get; set; }

    private EventSubscriptionDescriptor[] _descriptors = null!;
    private OutboxConsumerCatalog _catalog = null!;

    [GlobalSetup]
    public void Setup() {
        _descriptors = Enumerable.Range(0, DescriptorCount)
            .Select(index => new EventSubscriptionDescriptor {
                ConsumerId = $"consumer-{index}",
                EventType = index == 0 ? typeof(OutboxBenchmarkEvent) : typeof(UnrelatedBenchmarkEvent),
                Plane = EventPlane.Integration,
                ServiceType = typeof(OutboxConsumerLookupBenchmarks),
                Order = index,
                InvokeAsync = static (_, _, _, _) => ValueTask.CompletedTask
            })
            .ToArray();
        _catalog = new OutboxConsumerCatalog(_descriptors);
    }

    [Benchmark(Baseline = true)]
    public int LegacyPerPublishScan() {
        var consumers = _descriptors
            .Where(descriptor => descriptor.Plane is EventPlane.Integration
                                 && descriptor.EventType == typeof(OutboxBenchmarkEvent)
                                 && descriptor.InvokeAsync is not null)
            .OrderBy(descriptor => descriptor.Order)
            .ToArray();
        var duplicate = consumers
            .Where(descriptor => !string.IsNullOrWhiteSpace(descriptor.ConsumerId))
            .GroupBy(descriptor => descriptor.ConsumerId, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1);
        var missingId = consumers.FirstOrDefault(descriptor => string.IsNullOrWhiteSpace(descriptor.ConsumerId));
        return duplicate is null && missingId is null ? consumers.Length : -1;
    }

    [Benchmark]
    public int IndexedCatalogLookup() {
        return _catalog.GetConsumers(typeof(OutboxBenchmarkEvent)).Count;
    }
}

public sealed record OutboxBenchmarkEvent(int Id, string Name) : IIntegrationEvent;

public sealed record UnrelatedBenchmarkEvent(int Id) : IIntegrationEvent;

internal sealed class CapturingStore : IOutboxStore {
    public OutboxMessage? Last { get; private set; }

    public ValueTask AppendAsync(OutboxMessage message, CancellationToken ct) {
        Last = message;
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<OutboxMessage>> ClaimPendingAsync(
        Guid lockId,
        DateTimeOffset leaseUntil,
        int batchSize,
        IReadOnlyCollection<string> heldRoles,
        CancellationToken ct) {
        throw new NotSupportedException();
    }

    public ValueTask<bool> ReleaseClaimAsync(Guid deliveryId, Guid lockId, CancellationToken ct) {
        throw new NotSupportedException();
    }

    public ValueTask<bool> MarkProcessedAsync(
        Guid deliveryId,
        Guid lockId,
        DateTimeOffset processedOnUtc,
        CancellationToken ct) {
        throw new NotSupportedException();
    }

    public ValueTask<bool> MarkFailedAsync(
        Guid deliveryId,
        Guid lockId,
        string error,
        DateTimeOffset retryVisibleAfterUtc,
        CancellationToken ct) {
        throw new NotSupportedException();
    }

    public ValueTask<bool> MarkPermanentlyFailedAsync(
        Guid deliveryId,
        Guid lockId,
        string error,
        CancellationToken ct) {
        throw new NotSupportedException();
    }

    public ValueTask<int> PurgeProcessedAsync(DateTimeOffset olderThanUtc, CancellationToken ct) {
        throw new NotSupportedException();
    }
}

internal sealed class EmptyProvider : IServiceProvider {
    public static readonly EmptyProvider Instance = new();

    public object? GetService(Type serviceType) {
        return null;
    }
}
