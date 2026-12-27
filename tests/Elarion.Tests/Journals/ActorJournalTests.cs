using System.Collections.Concurrent;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Journals;
using Elarion.Abstractions.Queues;
using Elarion.Actors;
using Elarion.Journals;
using Elarion.Queues;
using Elarion.Tests.ActorJournals;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Journals;

/// <summary>Actors get the entries of their key in order, on whatever node they live (spec 0125).</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlActorJournalTests(ActorJournalFixture fixture) : IClassFixture<ActorJournalFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0125_FR001_FR002_AnActor_GetsTheEntriesOfItsKeyInOrder_AlsoWhenTurnsFail() {
        await using var node = await fixture.StartAsync();
        var failed = new ConcurrentDictionary<int, bool>();
        node.Script.Behavior = turn => turn.Number % 9 == 0 && failed.TryAdd(turn.Number, true) ? AppError.Internal("not yet") : null;
        var accounts = Accounts(10);
        await node.AppendAsync(accounts, 1, 300);
        await node.DoneAsync("account-local", "account-homed");
        node.AssertInOrder("homed", accounts, 1, 300);
        // It takes the entries of one type only.
        node.AssertInOrder("local", accounts, 1, 300, static number => number % 2 == 0);
    }

    [Fact]
    public async Task Spec0125_FR003_TheErrorAnActorAnswers_IsTheEntrys() {
        await using var node = await fixture.StartAsync();
        var accounts = Accounts(2);
        node.Script.Behavior = turn => turn.Actor == "homed" && turn.Number == 1 ? AppError.BusinessRule("no") : null;
        await node.AppendAsync(accounts, 1, 4);
        await node.WaitAsync(async () => await node.InfoAsync("account-homed") is { End: 4, Behind: 0, Dead: 1, Waiting: 1 });
        Assert.Equal([2, 4], node.Got("homed", accounts[0]));
        Assert.Empty(node.Got("homed", accounts[1]));

        node.Script.Behavior = static _ => null;
        await using var scope = node.Host.CreateScope();
        var queue = scope.Get<IQueueStore>();
        var dead = Assert.Single(await queue.ListAsync(new MessageFilter { Queue = "journal:account-homed", States = [MessageState.Dead] }, Ct));
        Assert.Equal("no", dead.Error?.Message);
        await queue.RetryAsync(dead.Id, Ct);
        await node.DoneAsync("account-homed");
        Assert.Equal([1, 3], node.Got("homed", accounts[1]));
    }

    [Fact]
    public async Task Spec0125_FR005_AnActorWithAHome_GetsItsEntriesThere_InOrder_AlsoAfterTheHomeMoved() {
        var turns = new ConcurrentQueue<ActorTurn>();
        MutableRoleLease here = new() { Role = "actors", IsHeld = true }, there = new() { Role = "actors" };
        await using var first = await fixture.StartAsync(node => node.Homed("first", turns, here));
        await using var second = await fixture.JoinAsync(first, node => node.Homed("second", turns, there));
        await first.WaitAsync(() => Task.FromResult(first.Worker.SliceCount > 0 && second.Worker.SliceCount > 0));
        var accounts = Accounts(20);
        await first.AppendAsync(accounts, 1, 200);
        await first.DoneAsync("account-homed");
        Assert.All(turns.Where(static turn => turn.Actor == "homed"), static turn => Assert.Equal("first", turn.Node));

        var appending = first.AppendAsync(accounts, 201, 400);
        here.IsHeld = false;
        await appending;
        there.IsHeld = true;
        await first.AppendAsync(accounts, 401, 500);
        await first.DoneAsync("account-homed");
        first.AssertInOrder("homed", accounts, 1, 500);
        Assert.Contains(turns, static turn => turn is { Actor: "homed", Node: "second" });
        Assert.Equal(0, (await first.InfoAsync("account-homed")).Dead);
    }

    [Fact]
    public async Task Spec0125_FR005_AnActorWithAHomeNobodyHolds_Waits_AndTheOthersGoOn() {
        var turns = new ConcurrentQueue<ActorTurn>();
        MutableRoleLease lease = new() { Role = "actors" };
        await using var node = await fixture.StartAsync(services => services.Homed("only", turns, lease));
        var accounts = Accounts(4);
        await node.AppendAsync(accounts, 1, 40);
        await node.DoneAsync("account-local");
        await node.WaitAsync(async () => await node.InfoAsync("account-homed") is { End: 40, Behind: 0, Waiting: 40, Dead: 0 });
        Assert.DoesNotContain(turns, static turn => turn.Actor == "homed");

        lease.IsHeld = true;
        await node.DoneAsync("account-homed");
        node.AssertInOrder("homed", accounts, 1, 40);
    }

    [Fact]
    public async Task Spec0125_FR005_AnActorOfAShard_GetsItsEntriesWhereTheShardIs() {
        var turns = new ConcurrentQueue<ActorTurn>();
        MutableRoleLease even = new() { Role = "shard-0", IsHeld = true }, odd = new() { Role = "shard-1", IsHeld = true };
        await using var first = await fixture.StartAsync(services => services.Sharded("first", turns, even));
        await using var second = await fixture.JoinAsync(first, services => services.Sharded("second", turns, odd));
        await first.WaitAsync(() => Task.FromResult(first.Worker.SliceCount > 0 && second.Worker.SliceCount > 0));
        var accounts = Accounts(20);
        await first.AppendAsync(accounts, 1, 400);
        await first.DoneAsync("account-sharded");
        first.AssertInOrder("sharded", accounts, 1, 400);
        Assert.All(turns.Where(static turn => turn.Actor == "sharded"),
            static turn => Assert.Equal(Shards.Of(turn.Key.ToString()) == 0 ? "first" : "second", turn.Node));
        Assert.Equal(2, turns.Where(static turn => turn.Actor == "sharded").Select(static turn => turn.Node).Distinct().Count());
    }

    private static Guid[] Accounts(int count) {
        return [.. Enumerable.Range(0, count).Select(static _ => Guid.NewGuid())];
    }
}

/// <summary>The same on SQLite, whose applications have one node.</summary>
public sealed class SqliteActorJournalTests(ActorJournalSqliteFixture fixture) : IClassFixture<ActorJournalSqliteFixture> {
    [Fact]
    public async Task Spec0125_FR001_AnActor_GetsTheEntriesOfItsKeyInOrder() {
        await using var node = await fixture.StartAsync();
        Guid[] accounts = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        await node.AppendAsync(accounts, 1, 60);
        await node.DoneAsync("account-homed", "account-sharded");
        node.AssertInOrder("homed", accounts, 1, 60);
        node.AssertInOrder("sharded", accounts, 1, 60);
    }
}

public static class ActorJournalSetup {
    public static void Add(IServiceCollection services) {
        services.AddSingleton(new ActorScript("only", new ConcurrentQueue<ActorTurn>()));
        ActorJournalTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        JournalSetup.Add(services);
    }

    public static void Homed(this IServiceCollection services, string node, ConcurrentQueue<ActorTurn> turns, IRoleLease lease) {
        services.AddSingleton(new ActorScript(node, turns));
        services.AddSingleton<IRoleLeaseRegistry>(new FakeRoleLeaseRegistry(lease));
        services.AddSingleton<IActorHomeLease>(new Home(lease));
    }

    public static void Sharded(this IServiceCollection services, string node, ConcurrentQueue<ActorTurn> turns, IRoleLease lease) {
        services.AddSingleton(new ActorScript(node, turns));
        services.AddSingleton<IRoleLeaseRegistry>(new FakeRoleLeaseRegistry(lease));
        services.AddSingleton<IActorPlacementResolver>(new Shards(lease));
    }
}

/// <summary>The home that a role lease stands for.</summary>
internal sealed class Home(IRoleLease lease) : IActorHomeLease {
    public string Role => lease.Role;
    public bool IsHeld => lease.IsHeld;
    public string? CurrentHolder => lease.CurrentHolder;
}

/// <summary>Two shards, of which a node holds one.</summary>
internal sealed class Shards(IRoleLease lease) : IActorPlacementResolver {
    public static int Of(string key) {
        return key[^1] % 2;
    }

    public ActorPlacementResolution Resolve(string actorName, string key) {
        var role = $"shard-{Of(key)}";
        return new ActorPlacementResolution(role == lease.Role && lease.IsHeld, null, null, role);
    }
}

public sealed class ActorJournalFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        ActorJournalSetup.Add(services);
    }

    public async Task<ActorJournalNode> StartAsync(Action<IServiceCollection>? services = null) {
        var host = await CreateHostAsync(StoreHost.Sql, services);
        return await ActorJournalNode.StartAsync(new JournalNode(StoreHostView.Of(host), host));
    }

    public async Task<ActorJournalNode> JoinAsync(ActorJournalNode node, Action<IServiceCollection> services) {
        var peer = CreatePeer((StoreTestHost)node.Journals.Owner, services);
        return await ActorJournalNode.StartAsync(new JournalNode(StoreHostView.Of(peer), peer));
    }
}

public sealed class ActorJournalSqliteFixture : SqliteStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        ActorJournalSetup.Add(services);
    }

    public async Task<ActorJournalNode> StartAsync() {
        var host = await CreateHostAsync(StoreHost.Sql, null);
        return await ActorJournalNode.StartAsync(new JournalNode(StoreHostView.Of(host), host));
    }
}

/// <summary>A node with the actors of the test module.</summary>
public sealed class ActorJournalNode : IAsyncDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ActorJournalNode(JournalNode journals) {
        Journals = journals;
    }

    public JournalNode Journals { get; }
    public StoreHostView Host => Journals.Host;
    public ActorScript Script => Host.Services.GetRequiredService<ActorScript>();
    internal JournalWorker Worker => Journals.Worker;

    public static async Task<ActorJournalNode> StartAsync(JournalNode journals) {
        await journals.StartAsync();
        return new ActorJournalNode(journals);
    }

    /// <summary>Appends the numbers, each for the account its remainder says, in transactions of ten.</summary>
    public async Task AppendAsync(Guid[] accounts, int first, int last) {
        foreach (var numbers in Enumerable.Range(first, last - first + 1).Chunk(10)) {
            await using var scope = Host.CreateScope();
            await scope.Get<IJournal<AccountEvent>>().AppendManyAsync([
                .. numbers.Select(number => number % 2 == 0
                    ? (AccountEvent)new Credited(accounts[number % accounts.Length], number)
                    : new Debited(accounts[number % accounts.Length], number))
            ], Ct);
        }
    }

    public IReadOnlyList<int> Got(string actor, Guid account) {
        return [.. Script.Turns.Where(turn => turn.Actor == actor && turn.Key == account).Select(static turn => turn.Number)];
    }

    /// <summary>Every account got its numbers, once each and in order.</summary>
    public void AssertInOrder(string actor, Guid[] accounts, int first, int last, Func<int, bool>? only = null) {
        for (var i = 0; i < accounts.Length; i++) {
            var index = i;
            Assert.Equal(Enumerable.Range(first, last - first + 1).Where(number => number % accounts.Length == index && only?.Invoke(number) != false),
                Got(actor, accounts[i]));
        }
    }

    public Task WaitAsync(Func<Task<bool>> condition) {
        return Journals.WaitAsync(condition);
    }

    public Task DoneAsync(params string[] consumers) {
        return Journals.DoneAsync(consumers);
    }

    public Task<JournalConsumerInfo> InfoAsync(string consumer) {
        return Journals.InfoAsync(consumer);
    }

    public ValueTask DisposeAsync() {
        return Journals.DisposeAsync();
    }
}
