using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Messaging.Outbox;
using Elarion.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Messaging;

/// <summary>
/// Spec 0042, FR-015: an integration event records the tenant it was published in, and its consumers run in that tenant's
/// scope; an event of the system scope or of no tenant records none.
/// </summary>
public sealed class OutboxTenantTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("tenant-a", false, "tenant-a")]
    [InlineData("tenant-a", true, null)]
    [InlineData(null, false, null)]
    public async Task Publish_RecordsTheTenantOfThePublisher(string? tenantId, bool system, string? recorded) {
        var tenant = new TenantContext(new FixedResolver(null));
        using var scope = tenantId is null ? null : tenant.Scope(tenantId);
        using var systemScope = system ? tenant.SystemScope() : null;
        var services = new ServiceCollection().AddSingleton<ITenantContext>(tenant).BuildServiceProvider();
        var store = new FakeOutboxStore();
        var bus = new OutboxIntegrationEventBus(store, Catalog((_, _, _, _) => ValueTask.CompletedTask), services,
            new OutboxOptions(), OutboxTestJson.Instance, TimeProvider.System);

        await bus.PublishAsync(new OutboxTestEvent(1, "a"), Ct);

        store.Appended.Should().ContainSingle().Which.TenantId.Should().Be(recorded);
    }

    [Theory]
    [InlineData("tenant-a")]
    [InlineData(null)]
    public async Task Delivery_RunsTheConsumersInTheRecordedTenant(string? recorded) {
        var store = new FakeOutboxStore();
        var id = Guid.CreateVersion7();
        store.Pending.Enqueue([
            new OutboxMessage {
                Id = id,
                MessageId = id,
                OccurredOnUtc = DateTimeOffset.UnixEpoch,
                EventType = typeof(OutboxTestEvent).FullName!,
                Payload = JsonSerializer.Serialize(new OutboxTestEvent(1, "a"), OutboxTestJson.Instance.Options),
                CorrelationId = Guid.NewGuid(),
                TenantId = recorded
            }
        ]);
        string? seen = "unset";
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxStore>(store);
        // The resolver of a worker resolves no tenant: only the recorded one can scope the consumer.
        services.AddScoped<ITenantContext>(static _ => new TenantContext(new FixedResolver(null)));
        await using var provider = services.BuildServiceProvider();
        var options = new OutboxOptions { PollingInterval = TimeSpan.FromMilliseconds(20) };
        var dispatcher = new OutboxEventDispatcher(
            Catalog((sp, _, _, _) => {
                seen = sp.GetRequiredService<ITenantContext>().TenantId;
                return ValueTask.CompletedTask;
            }),
            options, OutboxTestJson.Instance, NullLogger<OutboxEventDispatcher>.Instance);
        var service = new OutboxDeliveryService(provider.GetRequiredService<IServiceScopeFactory>(), dispatcher, options,
            new FakeTimeProvider(), NullLogger<OutboxDeliveryService>.Instance);

        await service.StartAsync(Ct);
        await store.Signal.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await service.StopAsync(Ct);

        store.Processed.Should().ContainSingle();
        seen.Should().Be(recorded);
    }

    private static OutboxConsumerCatalog Catalog(EventSubscriberInvokeDelegate invoke) {
        return new OutboxConsumerCatalog([
            new EventSubscriptionDescriptor {
                ConsumerId = "consumer",
                EventType = typeof(OutboxTestEvent),
                Plane = EventPlane.Integration,
                ServiceType = typeof(object),
                InvokeAsync = invoke
            }
        ]);
    }

    private sealed class FixedResolver(string? tenantId) : ITenantResolver {
        public string? Resolve() => tenantId;
    }
}
