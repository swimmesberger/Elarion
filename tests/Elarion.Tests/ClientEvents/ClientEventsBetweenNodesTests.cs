using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Serialization;
using Elarion.ClientEvents;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Coordination;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Elarion.Tests.ClientEvents;

/// <summary>
/// Client events between two nodes (ADR-0300): a publish on one node reaches the subscribers of both, over whatever channel the host
/// has.
/// </summary>
public abstract partial class ClientEventsBetweenNodesTests : IAsyncLifetime {
    private protected const string InvoiceTopic = "test.invoiceChanged";
    private const string TenantTopic = "test.tenantInvoiceChanged";
    private const string NoisyTopic = "test.noisyChanged";
    private const string PriceTopic = "test.priceChanged";

    private readonly List<IAsyncDisposable> _owned = [];

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected EventNode Here { get; private set; } = null!;

    private protected EventNode There { get; private set; } = null!;

    private protected abstract Task<(IServiceProvider Here, IServiceProvider There)> StartAsync();

    private protected T Own<T>(T owned) where T : IAsyncDisposable {
        _owned.Add(owned);
        return owned;
    }

    public async ValueTask InitializeAsync() {
        var (here, there) = await StartAsync();
        (Here, There) = (new EventNode(here), new EventNode(there));
    }

    public async ValueTask DisposeAsync() {
        for (var i = _owned.Count - 1; i >= 0; i--) await _owned[i].DisposeAsync();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Spec0150_FR017_APublish_ReachesTheSubscribersOfEveryNode_Once() {
        using var there = await There.SubscribeAsync((InvoiceTopic, ClientEventScope.Global));
        using var here = await Here.SubscribeAsync((InvoiceTopic, ClientEventScope.Global));
        var ids = Enumerable.Range(0, 20).Select(static _ => Guid.CreateVersion7()).ToArray();

        foreach (var id in ids) await Here.Publisher.PublishAsync(new InvoiceChanged { InvoiceId = id }, ClientEventScope.Global, Ct);

        var arrivedThere = await there.TakeAsync(ids.Length);
        var arrivedHere = await here.TakeAsync(ids.Length);
        arrivedThere.Select(static e => e.Payload).Should().Equal(ids.Select(static id => $$"""{"invoiceId":"{{id}}"}"""));
        arrivedHere.Should().Equal(arrivedThere);
        await QuietAsync();
        there.HasMore.Should().BeFalse();
        here.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task AUserScope_ReachesThatUserOnly() {
        using var alice = await There.SubscribeAsync((InvoiceTopic, ClientEventScope.User("alice")));
        using var bob = await There.SubscribeAsync((InvoiceTopic, ClientEventScope.User("bob")));

        await Here.PublishAsync(ClientEventScope.User("alice"));

        (await alice.TakeAsync(1))[0].Scope.Should().Be(ClientEventScope.User("alice"));
        await QuietAsync();
        bob.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0085_FR010_TenantScopes_ReachExactlyTheirSubscribers() {
        ClientEventScope[] scopes = [ClientEventScope.Tenant("tenant-a"), ClientEventScope.Tenant("tenant-b"), ClientEventScope.NoTenant];
        var streams = new List<EventStream>();
        foreach (var scope in scopes) streams.Add(await There.SubscribeAsync((TenantTopic, scope)));

        foreach (var scope in scopes)
            await Here.Publisher.PublishAsync(new TenantInvoiceChanged { InvoiceId = Guid.CreateVersion7() }, scope, Ct);

        for (var i = 0; i < scopes.Length; i++) (await streams[i].TakeAsync(1))[0].Scope.Should().Be(scopes[i]);
        await QuietAsync();
        streams.Should().OnlyContain(static stream => !stream.HasMore);
        streams.ForEach(static stream => stream.Dispose());
    }

    [Fact]
    public async Task Spec0150_FR030_WhatANodeCannotRead_IsIgnored_AndTheStreamStaysLive() {
        using var there = await There.SubscribeAsync((InvoiceTopic, ClientEventScope.Global), (TenantTopic, ClientEventScope.Tenant("tenant-a")));

        Here.Hints.Send(ClientEventHint.Channel, "not json");
        Here.Hints.Send(ClientEventHint.Channel, "{}");
        Here.Hints.Send(ClientEventHint.Channel, ClientEventHintTests.WithUnknownScopeKind());
        await Here.PublishAsync(ClientEventScope.Global);

        (await there.TakeAsync(1))[0].Topic.Should().Be(InvoiceTopic);
    }

    [Fact]
    public async Task Spec0150_FR019_AnEventLargerThanAHint_IsLogged_AndPublishingSucceeds() {
        using var here = await Here.SubscribeAsync((NoisyTopic, ClientEventScope.Global), (InvoiceTopic, ClientEventScope.Global));

        await Here.Publisher.PublishAsync(new NoisyChanged { Blob = new string('x', 9_000) }, ClientEventScope.Global, Ct);
        await Here.PublishAsync(ClientEventScope.Global);

        // The next one is the first to arrive, on the node that published as well: all nodes hear the same.
        (await here.TakeAsync(1))[0].Topic.Should().Be(InvoiceTopic);
        Here.Logs.Has(LogLevel.Error, NoisyTopic).Should().BeTrue();
    }

    // Each node reads the same feed and publishes for its own subscribers.
    [Fact]
    public async Task ATopicPublishedOnEveryNode_ReachesASubscriberOnce_AndStaysOnItsNode() {
        using var there = await There.SubscribeAsync((PriceTopic, ClientEventScope.Global), (InvoiceTopic, ClientEventScope.Global));
        using var here = await Here.SubscribeAsync((PriceTopic, ClientEventScope.Global), (InvoiceTopic, ClientEventScope.Global));

        await Here.Publisher.PublishAsync(new PriceChanged { Node = "here" }, ClientEventScope.Global, Ct);
        await There.Publisher.PublishAsync(new PriceChanged { Node = "there" }, ClientEventScope.Global, Ct);
        // An event that goes to all nodes, behind them: whatever was sent before it has arrived with it.
        await Here.PublishAsync(ClientEventScope.Global);

        var arrivedHere = await here.TakeAsync(2);
        var arrivedThere = await there.TakeAsync(2);
        arrivedHere[0].Payload.Should().Be("""{"node":"here"}""");
        arrivedThere[0].Payload.Should().Be("""{"node":"there"}""");
        arrivedHere[1].Topic.Should().Be(InvoiceTopic);
        arrivedThere[1].Topic.Should().Be(InvoiceTopic);
    }

    [Fact]
    public async Task ANodeWithoutSubscribers_DoesNotListen_ForTheEvents() {
        using var there = await There.SubscribeAsync((InvoiceTopic, ClientEventScope.Global));

        await Here.Publisher.PublishAsync(new InvoiceChanged { InvoiceId = Guid.CreateVersion7() }, ClientEventScope.Global, Ct);

        await there.TakeAsync(1);
        IsListening(Here.Services).Should().BeFalse();
        IsListening(There.Services).Should().BeTrue();
    }

    /// <summary>Whether the node listens on a channel, for whatever.</summary>
    private protected abstract bool IsListening(IServiceProvider services);

    // Long enough for something that was sent wrongly to arrive.
    private static Task QuietAsync() {
        return Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
    }

    internal static void ConfigureNode(IServiceCollection services) {
        services.ConfigureElarionJson(static json => json.TypeInfoResolvers.Add(NodeEventsContext.Default));
        services.AddElarionClientEvents(static events => events
            .AddTopic<InvoiceChanged>(InvoiceTopic)
            .AddTopic<NoisyChanged>(NoisyTopic)
            .AddTopic<PriceChanged>(PriceTopic, static topic => topic.PublishedOnEveryNode())
            .AddTopic<TenantInvoiceChanged>(TenantTopic, static topic => topic.PerTenant()));
    }

    internal sealed record InvoiceChanged : IClientEvent {
        public required Guid InvoiceId { get; init; }
    }

    internal sealed record NoisyChanged : IClientEvent {
        public required string Blob { get; init; }
    }

    internal sealed record PriceChanged : IClientEvent {
        public required string Node { get; init; }
    }

    internal sealed record TenantInvoiceChanged : IClientEvent {
        public required Guid InvoiceId { get; init; }
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(InvoiceChanged))]
    [JsonSerializable(typeof(NoisyChanged))]
    [JsonSerializable(typeof(PriceChanged))]
    [JsonSerializable(typeof(TenantInvoiceChanged))]
    private sealed partial class NodeEventsContext : JsonSerializerContext;

    private protected sealed class EventNode(IServiceProvider services) {
        public IServiceProvider Services => services;

        public INodeHints Hints => services.GetRequiredService<INodeHints>();

        public JobLogs Logs => services.GetRequiredService<JobLogs>();

        public IClientEventPublisher Publisher => services.GetRequiredService<IClientEventPublisher>();

        public ValueTask PublishAsync(ClientEventScope scope) {
            return Publisher.PublishAsync(new InvoiceChanged { InvoiceId = Guid.CreateVersion7() }, scope, Ct);
        }

        public EventStream Subscribe(params (string Topic, ClientEventScope Scope)[] subscriptions) {
            return new EventStream(services.GetRequiredService<IClientEventSubscriptionSource>().Subscribe(
                [.. subscriptions.Select(static s => new ClientEventSubscription { Topic = s.Topic, Scope = s.Scope })]));
        }

        /// <summary>Subscribes, and returns once the node hears the events of the others.</summary>
        public async Task<EventStream> SubscribeAsync(params (string Topic, ClientEventScope Scope)[] subscriptions) {
            var stream = Subscribe(subscriptions);
            await Hints.ListeningAsync(ClientEventHint.Channel, Ct);
            (await Hints.CatchUpAsync(Ct)).Should().BeTrue();
            stream.SkipConnected();
            return stream;
        }
    }

    private protected sealed class EventStream(ClientEventSubscriptionHandle handle) : IDisposable {
        public bool HasMore => handle.Events.TryPeek(out _);

        public async Task<IReadOnlyList<ClientEventEnvelope>> TakeAsync(int count) {
            var taken = new List<ClientEventEnvelope>();
            while (taken.Count < count) taken.Add(await handle.Events.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct));
            return taken;
        }

        public void SkipConnected() {
            while (handle.Events.TryPeek(out var next) && next.Topic == ClientEventControlEvents.Connected) handle.Events.TryRead(out _);
        }

        public void Dispose() {
            handle.Dispose();
        }
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlClientEventsTests(PostgreSqlMigrationsFixture fixture)
    : ClientEventsBetweenNodesTests, IClassFixture<PostgreSqlMigrationsFixture> {
    private string _database = "";

    private protected override async Task<(IServiceProvider Here, IServiceProvider There)> StartAsync() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        _database = await fixture.CreateDatabaseAsync(Ct);
        return (Own(HintNode.On(_database, configure: ConfigureNode)).Services, Own(HintNode.On(_database, configure: ConfigureNode)).Services);
    }

    private protected override bool IsListening(IServiceProvider services) {
        return PostgreSql(services).ListenerProcessId != 0;
    }

    [Fact]
    public async Task Spec0150_FR014_WhenTheNodeHears_ForTheFirstTimeOrAgain_EveryPageIsToldToQueryAgain() {
        // Subscribed before the node listens: an event of that moment is lost.
        using var first = There.Subscribe((InvoiceTopic, ClientEventScope.Global));
        using var second = There.Subscribe((InvoiceTopic, ClientEventScope.User("alice")));
        (await first.TakeAsync(1))[0].Topic.Should().Be(ClientEventControlEvents.Connected);
        (await second.TakeAsync(1))[0].Topic.Should().Be(ClientEventControlEvents.Connected);

        await using (var connection = new NpgsqlConnection(_database)) {
            await connection.OpenAsync(Ct);
            await using var kill = new NpgsqlCommand($"SELECT pg_terminate_backend({PostgreSql(There.Services).ListenerProcessId})", connection);
            await kill.ExecuteNonQueryAsync(Ct);
        }

        (await first.TakeAsync(1))[0].Topic.Should().Be(ClientEventControlEvents.Connected);
        (await second.TakeAsync(1))[0].Topic.Should().Be(ClientEventControlEvents.Connected);
        await Here.PublishAsync(ClientEventScope.Global);
        (await first.TakeAsync(1))[0].Topic.Should().Be(InvoiceTopic);
    }

    [Fact]
    public async Task Spec0150_FR017_TwoApplicationsInTwoSchemas_HearNothingOfEachOther() {
        var shop = new EventNode(Own(HintNode.On(_database, schema: "shop", configure: ConfigureNode)).Services);
        var office = new EventNode(Own(HintNode.On(_database, schema: "office", configure: ConfigureNode)).Services);
        using var inShop = await shop.SubscribeAsync((InvoiceTopic, ClientEventScope.Global));
        using var inOffice = await office.SubscribeAsync((InvoiceTopic, ClientEventScope.Global));

        await shop.PublishAsync(ClientEventScope.Global);
        await office.PublishAsync(ClientEventScope.User("somebody"));

        await inShop.TakeAsync(1);
        // The hint of the office went out after that of the shop, and has arrived.
        (await office.Hints.CatchUpAsync(Ct)).Should().BeTrue();
        inOffice.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0150_FR019_WhileTheDatabaseIsAway_PublishingSucceeds_WithoutAWait() {
        var away = new EventNode(Own(HintNode.On("Host=127.0.0.1;Port=1;Database=away;Username=away;Password=away", configure: ConfigureNode)).Services);

        var publishing = away.PublishAsync(ClientEventScope.Global);

        publishing.IsCompletedSuccessfully.Should().BeTrue();
        await publishing;
    }

    private static PostgreSqlHints PostgreSql(IServiceProvider services) {
        return (PostgreSqlHints)services.GetRequiredService<INodeHints>();
    }
}

/// <summary>A channel of the application's own instead of PostgreSQL's (FR-021), on a host without a database.</summary>
public sealed class OutsideChannelClientEventsTests : ClientEventsBetweenNodesTests {
    private readonly OutsideChannel _channel = new();

    private protected override Task<(IServiceProvider Here, IServiceProvider There)> StartAsync() {
        return Task.FromResult((Node(), Node()));
    }

    private protected override bool IsListening(IServiceProvider services) {
        return ((OutsideChannel.Node)services.GetRequiredService<INodeHints>()).IsListening;
    }

    private IServiceProvider Node() {
        var services = new ServiceCollection();
        services.AddSingleton<JobLogs>();
        services.AddLogging();
        services.AddSingleton<ILoggerProvider>(static sp => sp.GetRequiredService<JobLogs>());
        services.AddSingleton<INodeHints>(_ => _channel.AddNode());
        ConfigureNode(services);
        return Own(services.BuildServiceProvider());
    }
}

/// <summary>Client events on the only node of a host, which is the default.</summary>
public sealed class OneNodeClientEventsTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Spec 0150, FR-008: whoever is told by an event queries again, and must not get what an eviction is about to take away.
    [Fact]
    public async Task Spec0150_FR008_AnEvent_WaitsForTheHintsOfTheCommitsUnderWay() {
        await using var node = Node();
        var hints = node.GetRequiredService<INodeHints>();
        var order = new ConcurrentQueue<string>();
        await using var evictions = hints.Listen("evictions", new Recorder(order));
        using var stream = Subscribe(node);
        var commit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sending = hints.SendAsync("evictions", "evicted", commit.Task);

        var publishing = node.GetRequiredService<IClientEventPublisher>()
            .PublishAsync(new ClientEventsBetweenNodesTests.InvoiceChanged { InvoiceId = Guid.CreateVersion7() }, ClientEventScope.Global, Ct);

        publishing.IsCompleted.Should().BeFalse();
        stream.Events.TryRead(out _).Should().BeFalse();
        commit.SetResult(true);
        (await stream.Events.ReadAsync(Ct)).Topic.Should().Be("test.invoiceChanged");
        order.Should().Equal("evicted");
        await publishing;
        await sending;
    }

    [Fact]
    public async Task Spec0150_FR019_AnEventOfAnySize_IsDelivered_AtOnce() {
        await using var node = Node();
        using var stream = Subscribe(node);

        var publishing = node.GetRequiredService<IClientEventPublisher>()
            .PublishAsync(new ClientEventsBetweenNodesTests.NoisyChanged { Blob = new string('x', 9_000) }, ClientEventScope.Global, Ct);

        publishing.IsCompletedSuccessfully.Should().BeTrue();
        stream.Events.TryRead(out var delivered).Should().BeTrue();
        delivered!.Payload.Length.Should().BeGreaterThan(9_000);
        stream.Events.TryRead(out _).Should().BeFalse("the first subscriber is told nothing else");
        await publishing;
    }

    private static ServiceProvider Node() {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        ClientEventsBetweenNodesTests.ConfigureNode(services);
        return services.BuildServiceProvider();
    }

    private static ClientEventSubscriptionHandle Subscribe(IServiceProvider node) {
        return node.GetRequiredService<IClientEventSubscriptionSource>().Subscribe([
            new ClientEventSubscription { Topic = "test.invoiceChanged", Scope = ClientEventScope.Global },
            new ClientEventSubscription { Topic = "test.noisyChanged", Scope = ClientEventScope.Global }
        ]);
    }

    private sealed class Recorder(ConcurrentQueue<string> order) : INodeHintListener {
        public void Received(string text) {
            order.Enqueue(text);
        }

        public void Listening() {
        }
    }
}

/// <summary>The form in which nodes, of two builds too, tell each other of an event.</summary>
public sealed class ClientEventHintTests {
    private static ClientEventEnvelope Envelope(ClientEventScope scope) {
        return new ClientEventEnvelope {
            Id = Guid.CreateVersion7(),
            Topic = "test.tenantInvoiceChanged",
            Scope = scope,
            Payload = "{}"
        };
    }

    /// <summary>A well-formed hint whose scope kind no build knows yet, as a newer node would send it.</summary>
    internal static string WithUnknownScopeKind() {
        var text = ClientEventHint.Serialize(Envelope(ClientEventScope.Tenant("tenant-a")));
        const string known = "\"ScopeKind\":3";
        text.Should().Contain(known);
        return text.Replace(known, "\"ScopeKind\":99", StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Spec0085_FR010_TenantScopes_SurviveTheWay(bool inTenant) {
        var envelope = Envelope(inTenant ? ClientEventScope.Tenant("tenant-a") : ClientEventScope.NoTenant);

        ClientEventHint.TryDeserialize(ClientEventHint.Serialize(envelope), out var parsed).Should().BeTrue();

        parsed.Should().Be(envelope);
    }

    // A node of the build before reads and writes exactly this, on this channel.
    [Fact]
    public void Spec0150_FR028_TheChannelAndTheText_AreThoseOfTheBuildBefore() {
        var id = Guid.Parse("0197c3a0-0000-7000-8000-000000000001");

        ClientEventHint.Channel.Should().Be("elarion_client_events");
        ClientEventHint.Serialize(Envelope(ClientEventScope.Tenant("tenant-a")) with { Id = id }).Should().Be(
            """{"Id":"0197c3a0-0000-7000-8000-000000000001","Topic":"test.tenantInvoiceChanged","ScopeKind":3,"ScopeValue":"tenant-a","Payload":"{}"}""");
    }

    [Fact]
    public void Spec0085_FR010_TheExistingKindsKeepTheirNumbers() {
        // An older node reads these numbers; a renumbering would misroute events during a rolling deployment.
        ((int)ClientEventScopeKind.Global).Should().Be(0);
        ((int)ClientEventScopeKind.User).Should().Be(1);
        ((int)ClientEventScopeKind.Resource).Should().Be(2);
        ((int)ClientEventScopeKind.Tenant).Should().Be(3);
        ((int)ClientEventScopeKind.NoTenant).Should().Be(4);
    }

    [Fact]
    public void Spec0085_FR010_AnUnknownScopeKind_IsRefusedWithoutThrowing() {
        var read = () => ClientEventHint.TryDeserialize(WithUnknownScopeKind(), out _);

        read.Should().NotThrow().Which.Should().BeFalse();
    }

    [Fact]
    public void Spec0085_FR010_ATenantScopeWithoutItsValue_IsRefusedWithoutThrowing() {
        var text = ClientEventHint.Serialize(Envelope(ClientEventScope.Tenant("tenant-a")))
            .Replace("\"ScopeValue\":\"tenant-a\"", "\"ScopeValue\":null", StringComparison.Ordinal);

        ClientEventHint.TryDeserialize(text, out _).Should().BeFalse();
    }
}
