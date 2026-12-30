using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Queues;
using Elarion.Journals;
using Elarion.Queues;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Journals;

public sealed class SqliteUnreadableEntryTests() : UnreadableEntryScenarios(false);

[Trait("Category", "Integration")]
public sealed class PostgreSqlUnreadableEntryTests() : UnreadableEntryScenarios(true);

/// <summary>
/// Entries a node of the build before cannot read while a deployment rolls (spec 0161, FR-016 and FR-018): they wait in the private queue
/// of the consumer with the later ones of their keys, no attempt is used up, and the other entries go on.
/// </summary>
public abstract class UnreadableEntryScenarios(bool postgreSql) {
    // The older build cannot read an entry with such a number.
    private const int New = 100;
    // A key whose entries one worker reads in one batch with those of the key "a".
    private static readonly string BesideA = Enumerable.Range(0, 1000).Select(static number => $"b{number}")
        .First(static key => JournalHash.SliceOf(JournalHash.BucketOf(key, default)) == JournalHash.SliceOf(JournalHash.BucketOf("a", default)));
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(5);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly JournalScript _script = new();

    [Fact]
    public async Task Spec0161_FR016_FR018_AnEntryWithAnUnknownValue_AndTheLaterOnesOfItsKey_WaitInOrder_AndTheOthersGoOn() {
        await using var nodes = await StartAsync(static services =>
            TwoBuilds.CannotRead<OrderPaid>(services, static entry => entry.Number >= New));
        await AppendAsync(nodes, new OrderPaid("a", 1), new OrderPaid("a", New), new OrderPaid("a", 3), new OrderPaid(BesideA, 4));

        await nodes.OlderReadsAsync();

        await AssertHandledAndWaitingAsync(nodes, "order-state", [1, 4], 2);
        await AssertHandledAndWaitingAsync(nodes, "order-paid", [1, 4], 2);
        var waiting = await nodes.MessagesAsync("journal:order-state");
        Assert.Equal([(MessageState.Waiting, 0, QueueErrors.Unreadable), (MessageState.Blocked, 0, null)],
            waiting.OrderBy(static info => info.Error is null).Select(static info => (info.State, info.Attempts, info.Error?.Code)));

        nodes.Clock.Advance(FirstDelay);
        await nodes.NewerReadsAsync();
        await AssertHandledAndWaitingAsync(nodes, "order-state", [1, 4, New, 3], 0);
        await AssertHandledAndWaitingAsync(nodes, "order-paid", [1, 4, New, 3], 0);
        Assert.All(_script.Calls, static call => Assert.Equal(1, call.Attempt));
    }

    [Fact]
    public async Task Spec0161_FR016_AnEntryOfATypeTheOlderBuildDoesNotKnow_WaitsForTheNewer() {
        await using var nodes = await StartAsync(static services => {
            var journal = services.Single(static service => service.ImplementationInstance is JournalDescriptor { Name: "orders" });
            services.Remove(journal);
            var known = (JournalDescriptor)journal.ImplementationInstance!;
            services.AddSingleton(known with { Entries = [.. known.Entries.Where(static entry => entry.Name != "placed")] });
        });
        await AppendAsync(nodes, new OrderPlaced("a", 1, 12.5m), new OrderPaid(BesideA, 2));

        await nodes.OlderReadsAsync();
        await AssertHandledAndWaitingAsync(nodes, "order-state", [2], 1);

        nodes.Clock.Advance(FirstDelay);
        await nodes.NewerReadsAsync();
        await AssertHandledAndWaitingAsync(nodes, "order-state", [2, 1], 0);
    }

    [Fact]
    public async Task Spec0161_FR016_TheLogAndTheStoredError_NameTheEntry_AndNotTheContent() {
        await using var nodes = await StartAsync(static services =>
            TwoBuilds.CannotRead<OrderPaid>(services, static entry => entry.Number >= New));
        await AppendAsync(nodes, new OrderPaid("content-1", New));

        await nodes.OlderReadsAsync();

        var waiting = await nodes.MessagesAsync("journal:order-state");
        Assert.DoesNotContain("content-", nodes.Logs.Printed + string.Join('\n', waiting.Select(static info => info.Error)));
        Assert.Contains(nodes.Logs.Of(LogLevel.Warning), static message => message.Contains("('paid') of the journal 'orders'", StringComparison.Ordinal)
                                                                          && message.EndsWith($"Cannot be read as '{typeof(OrderPaid).FullName}'.", StringComparison.Ordinal));
    }

    private async Task AssertHandledAndWaitingAsync(TwoBuilds nodes, string consumer, int[] handled, int waiting) {
        Assert.Equal(handled, _script.Calls.Where(call => call.Consumer == consumer).SelectMany(static call => call.Numbers));
        var info = await nodes.InAsync(async services =>
            (await services.GetRequiredService<IJournalControl>().ListAsync(Ct)).Single(info => info.Name == consumer));
        Assert.Equal((0, waiting, 0), (info.Behind, info.Waiting, info.Dead));
    }

    private static Task AppendAsync(TwoBuilds nodes, params OrderEntry[] entries) {
        return nodes.RunInScopeAsync(async (services, ct) =>
            await services.GetRequiredService<IJournal<OrderEntry>>().AppendManyAsync(entries, ct), cancellationToken: Ct);
    }

    private Task<TwoBuilds> StartAsync(Action<IServiceCollection> older) {
        return new TwoBuilds(nameof(UnreadableEntryScenarios), postgreSql, elarion => {
            JournalTestsModuleElarionModuleServices.RecordUses(elarion.Services, false);
            JournalsPackageDefaults.Register(elarion);
            QueuesPackageDefaults.Register(elarion);
            elarion.Services.AddSingleton(_script);
            JournalTestsModuleElarionModuleServices.ConfigureDefaultServices(elarion.Services);
        }, older).StartAsync();
    }
}
