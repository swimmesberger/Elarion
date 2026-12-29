using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Queues;
using Elarion.Messaging.Journals;
using Elarion.Tests.Events;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Messaging;

/// <summary>
/// An integration event a node of the build before cannot read (spec 0161, FR-016): every consumer still gets it, once, from a
/// node of the newer build. The databases below it, the tests of the queue and the journal cover.
/// </summary>
public sealed class UnreadableEventTests {
    private const int New = 100;
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(5);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly EventScript _script = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0161_FR016_AnEventTheOlderBuildCannotRead_WaitsForTheNewer_AlsoWhereItNamesTheRole(bool byRole) {
        await using var nodes = await new TwoBuilds(false, elarion => {
            MessagingJournalsPackageDefaults.Register(elarion);
            elarion.Services.AddSingleton(_script);
            EventTestsModuleElarionModuleServices.ConfigureDefaultServices(elarion.Services);
            if (byRole)
                EventSetup.Change(elarion.Services, "events.Elarion.Tests.Events.ShipOrder", static subscription => subscription with {
                    ResolveDeliveryRole = static (_, @event) => ((OrderPlaced)@event).Number < 0 ? "gateway" : null
                });
        }, static services => TwoBuilds.CannotRead<OrderPlaced>(services, static placed => placed.Number >= New)).StartAsync();
        await PublishAsync(nodes, new OrderPlaced("new", New));
        await PublishAsync(nodes, new OrderPlaced("old", 1));

        await nodes.OlderReadsAsync();
        await nodes.OlderRunsAsync();

        Assert.Equal((0, 3), (_script.CallsOf("new").Count, _script.CallsOf("old").Count));
        MessageInfo[] waiting = [.. await nodes.MessagesAsync("event:"), .. await nodes.MessagesAsync("journal:")];
        Assert.Equal(byRole ? 1 : 0, waiting.Count(static info => info.Name.StartsWith("journal:", StringComparison.Ordinal)));
        Assert.Equal(3, waiting.Length);
        Assert.All(waiting, static info => Assert.Equal((MessageState.Waiting, 0, QueueErrors.Unreadable), (info.State, info.Attempts, info.Error?.Code)));

        nodes.Clock.Advance(FirstDelay);
        await nodes.NewerReadsAsync();
        await nodes.NewerRunsAsync();
        Assert.Equal([nameof(OrderMails), nameof(ProjectOrder), nameof(ShipOrder)], _script.CallsOf("new").Select(static call => call.Consumer).Order());
        Assert.Empty(await nodes.MessagesAsync("event:"));
        Assert.Empty(await nodes.MessagesAsync("journal:"));
    }

    private static Task PublishAsync(TwoBuilds nodes, OrderPlaced placed) {
        return nodes.RunInScopeAsync(async (services, ct) => await services.GetRequiredService<IIntegrationEventBus>().PublishAsync(placed, ct),
            cancellationToken: Ct);
    }
}
