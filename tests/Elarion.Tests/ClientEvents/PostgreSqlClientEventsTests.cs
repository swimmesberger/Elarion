using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Serialization;
using Elarion.ClientEvents;
using Elarion.ClientEvents.PostgreSql;
using Elarion.Abstractions.Hosting;
using Elarion.Hosting;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.ClientEvents;

/// <summary>
/// Starts a disposable PostgreSQL container for the client-event <c>LISTEN/NOTIFY</c> integration tests.
/// No schema is needed — the broadcaster rides notifications only. When Docker is not available the fixture
/// records a skip reason instead of failing, so the suite still runs (and these tests skip) without Docker.
/// </summary>
public sealed class PostgreSqlClientEventsFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;

    /// <summary>Gets a value indicating whether the container started.</summary>
    public bool IsAvailable { get; private set; }

    /// <summary>Gets the reason the integration tests are skipped when <see cref="IsAvailable"/> is false.</summary>
    public string SkipReason { get; private set; } = "";

    /// <summary>Gets the container connection string.</summary>
    public string ConnectionString { get; private set; } = "";

    public async ValueTask InitializeAsync() {
        PostgreSqlContainer container;
        try {
            // Build() validates the Docker endpoint, so it must run inside the guard too.
            container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
        }
        catch (Exception ex) {
            // The only expected failure here is Docker being unavailable; surface it as a skip.
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
            return;
        }

        _container = container;
        ConnectionString = container.GetConnectionString();
        IsAvailable = true;
    }

    public async ValueTask DisposeAsync() {
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }
}

/// <summary>
/// Cross-node delivery tests for the PostgreSQL <c>LISTEN/NOTIFY</c> client-event broadcaster: two
/// independent runtime+listener pairs over one database — the multi-node topology — where a publish on one
/// node must reach the other node's subscribers (and the publishing node's own, through the same loop-back
/// path). Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed partial class PostgreSqlClientEventsIntegrationTests(PostgreSqlClientEventsFixture fixture)
    : IClassFixture<PostgreSqlClientEventsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(15);

    // Long enough for a wrongly-sent notification to arrive, short enough to keep the suite fast.
    private static readonly TimeSpan QuietWindow = TimeSpan.FromMilliseconds(750);

    private sealed record InvoiceChanged : IClientEvent {
        public required Guid InvoiceId { get; init; }
    }

    private sealed record NoisyChanged : IClientEvent {
        public required string Blob { get; init; }
    }

    private sealed record TenantInvoiceChanged : IClientEvent {
        public required Guid InvoiceId { get; init; }
    }

    [JsonSerializable(typeof(InvoiceChanged))]
    [JsonSerializable(typeof(NoisyChanged))]
    [JsonSerializable(typeof(TenantInvoiceChanged))]
    private sealed partial class PostgreSqlClientEventTestContext : JsonSerializerContext;

    private static ClientEventSubscription Subscription(string topic, ClientEventScope scope) {
        return new ClientEventSubscription { Topic = topic, Scope = scope };
    }

    [Fact]
    public async Task PublishOnOneNode_ReachesSubscribersOnEveryNode() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var nodeA = await EventNode.StartAsync(fixture.ConnectionString, Ct);
        await using var nodeB = await EventNode.StartAsync(fixture.ConnectionString, Ct);
        using var remote = nodeB.Source.Subscribe([Subscription("test.invoiceChanged", ClientEventScope.Global)]);
        using var local = nodeA.Source.Subscribe([Subscription("test.invoiceChanged", ClientEventScope.Global)]);

        var invoiceId = Guid.CreateVersion7();
        await nodeA.Publisher.PublishAsync(new InvoiceChanged { InvoiceId = invoiceId }, ClientEventScope.Global, Ct);

        var onB = await remote.Events.ReadAsync(Ct).AsTask().WaitAsync(DeliveryTimeout, Ct);
        // The publishing node observes its own event through the same loop-back path.
        var onA = await local.Events.ReadAsync(Ct).AsTask().WaitAsync(DeliveryTimeout, Ct);

        onB.Topic.Should().Be("test.invoiceChanged");
        onB.Payload.Should().Contain(invoiceId.ToString());
        onA.Id.Should().Be(onB.Id);
        onA.Payload.Should().Be(onB.Payload);
    }

    [Fact]
    public async Task ThePackageDefault_CarriesAPublishAcrossNodes_OnEachHostsOwnDataSource() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var nodeA = await EventNode.StartComposedAsync(fixture.ConnectionString, Ct);
        await using var nodeB = await EventNode.StartComposedAsync(fixture.ConnectionString, Ct);
        using var remote = nodeB.Source.Subscribe([Subscription("test.invoiceChanged", ClientEventScope.Global)]);

        var invoiceId = Guid.CreateVersion7();
        await nodeA.Publisher.PublishAsync(new InvoiceChanged { InvoiceId = invoiceId }, ClientEventScope.Global, Ct);

        var onB = await remote.Events.ReadAsync(Ct).AsTask().WaitAsync(DeliveryTimeout, Ct);
        onB.Payload.Should().Contain(invoiceId.ToString());
    }

    [Fact]
    public async Task UserScope_SurvivesTheWire_AndStaysInvisibleToOtherUsers() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var nodeA = await EventNode.StartAsync(fixture.ConnectionString, Ct);
        await using var nodeB = await EventNode.StartAsync(fixture.ConnectionString, Ct);
        using var alice = nodeB.Source.Subscribe([Subscription("test.invoiceChanged", ClientEventScope.User("alice"))]);
        using var bob = nodeB.Source.Subscribe([Subscription("test.invoiceChanged", ClientEventScope.User("bob"))]);

        await nodeA.Publisher.PublishAsync(
            new InvoiceChanged { InvoiceId = Guid.CreateVersion7() }, ClientEventScope.User("alice"), Ct);

        var delivered = await alice.Events.ReadAsync(Ct).AsTask().WaitAsync(DeliveryTimeout, Ct);
        delivered.Scope.Should().Be(ClientEventScope.User("alice"));

        await Task.Delay(QuietWindow, Ct);
        bob.Events.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task MalformedNotification_IsIgnored_AndTheStreamStaysLive() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var node = await EventNode.StartAsync(fixture.ConnectionString, Ct);
        using var handle = node.Source.Subscribe([Subscription("test.invoiceChanged", ClientEventScope.Global)]);

        await using (var command = node.Broadcaster.DataSource.CreateCommand("SELECT pg_notify($1, $2)")) {
            command.Parameters.AddWithValue(new PostgreSqlClientEventOptions().ChannelName);
            command.Parameters.AddWithValue("not json");
            await command.ExecuteNonQueryAsync(Ct);
        }

        await Task.Delay(QuietWindow, Ct);
        handle.Events.TryRead(out _).Should().BeFalse();

        await node.Publisher.PublishAsync(
            new InvoiceChanged { InvoiceId = Guid.CreateVersion7() }, ClientEventScope.Global, Ct);
        var delivered = await handle.Events.ReadAsync(Ct).AsTask().WaitAsync(DeliveryTimeout, Ct);
        delivered.Topic.Should().Be("test.invoiceChanged");
    }

    [Fact]
    public async Task OversizedPayload_IsDroppedEverywhere_InsteadOfDivergingAcrossNodes() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var node = await EventNode.StartAsync(fixture.ConnectionString, Ct);
        using var handle = node.Source.Subscribe([Subscription("test.noisyChanged", ClientEventScope.Global)]);

        await node.Publisher.PublishAsync(
            new NoisyChanged { Blob = new string('x', 9_000) }, ClientEventScope.Global, Ct);

        await Task.Delay(QuietWindow, Ct);
        handle.Events.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task FirstListenEstablishment_DeliversTheConnectedHint() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        // Subscribe BEFORE the listener starts: notifications sent in that window are lost (SSE serves
        // immediately; the first connect attempt can back off), so the first establishment itself must tell
        // subscribers to re-query — not only reconnects.
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureElarionJson(o => o.TypeInfoResolvers.Add(PostgreSqlClientEventTestContext.Default));
        services.AddElarionClientEvents(events => events.AddTopic<InvoiceChanged>("test.invoiceChanged"));
        services.AddElarionPostgreSqlClientEvents(fixture.ConnectionString);
        await using var provider = services.BuildServiceProvider();

        var source = provider.GetRequiredService<IClientEventSubscriptionSource>();
        using var handle = source.Subscribe([Subscription("test.invoiceChanged", ClientEventScope.Global)]);

        var listener = provider.GetServices<IHostedService>().OfType<PostgreSqlClientEventListener>().Single();
        await listener.StartAsync(Ct);
        try {
            await listener.Listening.WaitAsync(TimeSpan.FromSeconds(30), Ct);

            var control = await handle.Events.ReadAsync(Ct).AsTask().WaitAsync(DeliveryTimeout, Ct);
            control.Topic.Should().Be(ClientEventControlEvents.Connected);
        }
        finally {
            await listener.StopAsync(CancellationToken.None);
            listener.Dispose();
        }
    }

    [Fact]
    public async Task TerminatedListenConnection_ReconnectsDeliversTheConnectedHint_AndStaysLive() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var node = await EventNode.StartAsync(fixture.ConnectionString, Ct);
        using var handle = node.Source.Subscribe([Subscription("test.invoiceChanged", ClientEventScope.Global)]);

        await TerminateListenBackendsAsync(fixture.ConnectionString, Ct);

        // The re-established LISTEN makes every local subscriber re-query (events may have been missed) …
        var control = await handle.Events.ReadAsync(Ct).AsTask().WaitAsync(DeliveryTimeout, Ct);
        control.Topic.Should().Be(ClientEventControlEvents.Connected);

        // … and the stream is live again end-to-end.
        var invoiceId = Guid.CreateVersion7();
        await node.Publisher.PublishAsync(new InvoiceChanged { InvoiceId = invoiceId }, ClientEventScope.Global, Ct);
        var delivered = await handle.Events.ReadAsync(Ct).AsTask().WaitAsync(DeliveryTimeout, Ct);
        delivered.Topic.Should().Be("test.invoiceChanged");
        delivered.Payload.Should().Contain(invoiceId.ToString());
    }

    [Fact]
    public async Task Spec0085_FR010_TenantScopes_CrossTheWire_ToExactlyTheirSubscribers() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var nodeA = await EventNode.StartAsync(fixture.ConnectionString, Ct);
        await using var nodeB = await EventNode.StartAsync(fixture.ConnectionString, Ct);
        const string topic = "test.tenantInvoiceChanged";
        using var inA = nodeB.Source.Subscribe([Subscription(topic, ClientEventScope.Tenant("tenant-a"))]);
        using var inB = nodeB.Source.Subscribe([Subscription(topic, ClientEventScope.Tenant("tenant-b"))]);
        using var inNone = nodeB.Source.Subscribe([Subscription(topic, ClientEventScope.NoTenant)]);

        var forA = Guid.CreateVersion7();
        var forB = Guid.CreateVersion7();
        var forNone = Guid.CreateVersion7();
        await nodeA.Publisher.PublishAsync(
            new TenantInvoiceChanged { InvoiceId = forA }, ClientEventScope.Tenant("tenant-a"), Ct);
        await nodeA.Publisher.PublishAsync(
            new TenantInvoiceChanged { InvoiceId = forB }, ClientEventScope.Tenant("tenant-b"), Ct);
        await nodeA.Publisher.PublishAsync(
            new TenantInvoiceChanged { InvoiceId = forNone }, ClientEventScope.NoTenant, Ct);

        var onA = await inA.Events.ReadAsync(Ct).AsTask().WaitAsync(DeliveryTimeout, Ct);
        var onB = await inB.Events.ReadAsync(Ct).AsTask().WaitAsync(DeliveryTimeout, Ct);
        var onNone = await inNone.Events.ReadAsync(Ct).AsTask().WaitAsync(DeliveryTimeout, Ct);
        onA.Scope.Should().Be(ClientEventScope.Tenant("tenant-a"));
        onA.Payload.Should().Contain(forA.ToString());
        onB.Scope.Should().Be(ClientEventScope.Tenant("tenant-b"));
        onB.Payload.Should().Contain(forB.ToString());
        onNone.Scope.Should().Be(ClientEventScope.NoTenant);
        onNone.Payload.Should().Contain(forNone.ToString());

        await Task.Delay(QuietWindow, Ct);
        inA.Events.TryRead(out _).Should().BeFalse();
        inB.Events.TryRead(out _).Should().BeFalse();
        inNone.Events.TryRead(out _).Should().BeFalse();
    }

    [Fact]
    public async Task Spec0085_FR010_NotificationOfAnUnknownScopeKind_IsDropped_AndTheStreamStaysLive() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var node = await EventNode.StartAsync(fixture.ConnectionString, Ct);
        using var handle = node.Source.Subscribe([
            Subscription("test.invoiceChanged", ClientEventScope.Global),
            Subscription("test.tenantInvoiceChanged", ClientEventScope.Tenant("tenant-a"))
        ]);

        // What a node of a newer build would send: a well-formed frame whose scope kind this build does not know.
        await using (var command = node.Broadcaster.DataSource.CreateCommand("SELECT pg_notify($1, $2)")) {
            command.Parameters.AddWithValue(new PostgreSqlClientEventOptions().ChannelName);
            command.Parameters.AddWithValue(PostgreSqlClientEventPayloadTests.WithUnknownScopeKind());
            await command.ExecuteNonQueryAsync(Ct);
        }

        await Task.Delay(QuietWindow, Ct);
        handle.Events.TryRead(out _).Should().BeFalse();

        await node.Publisher.PublishAsync(
            new TenantInvoiceChanged { InvoiceId = Guid.CreateVersion7() }, ClientEventScope.Tenant("tenant-a"), Ct);
        var delivered = await handle.Events.ReadAsync(Ct).AsTask().WaitAsync(DeliveryTimeout, Ct);
        delivered.Topic.Should().Be("test.tenantInvoiceChanged");
    }

    /// <summary>Kills the LISTEN backend(s) server-side, simulating a dropped listen connection.</summary>
    private static async Task TerminateListenBackendsAsync(string connectionString, CancellationToken ct) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT pg_terminate_backend(pid) FROM pg_stat_activity " +
            "WHERE pid <> pg_backend_pid() AND query ILIKE 'LISTEN%'";
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>One "node": a full client-event runtime with its running listener over its own data source.</summary>
    private sealed class EventNode : IAsyncDisposable {
        private readonly IAsyncDisposable _owner;
        private readonly PostgreSqlClientEventListener _listener;

        private EventNode(IServiceProvider provider, IAsyncDisposable owner, PostgreSqlClientEventListener listener) {
            _owner = owner;
            _listener = listener;
            Source = provider.GetRequiredService<IClientEventSubscriptionSource>();
            Publisher = provider.GetRequiredService<IClientEventPublisher>();
            Broadcaster = provider.GetRequiredService<PostgreSqlClientEventBroadcaster>();
        }

        public IClientEventSubscriptionSource Source { get; }

        public IClientEventPublisher Publisher { get; }

        public PostgreSqlClientEventBroadcaster Broadcaster { get; }

        public static async Task<EventNode> StartAsync(string connectionString, CancellationToken cancellationToken) {
            var services = new ServiceCollection();
            services.AddLogging();
            services.ConfigureElarionJson(o => o.TypeInfoResolvers.Add(PostgreSqlClientEventTestContext.Default));
            AddTopics(services);
            services.AddElarionPostgreSqlClientEvents(connectionString);

            var provider = services.BuildServiceProvider();
            return await ListenAsync(provider, provider, cancellationToken);
        }

        /// <summary>
        /// A node as a host composes it: the database named once (<c>UsePostgreSql</c>), the topics a module's
        /// generated registration declares, and the package's default registration, which puts the broadcaster on the
        /// host's data source.
        /// </summary>
        public static async Task<EventNode> StartComposedAsync(string connectionString, CancellationToken cancellationToken) {
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
                EnvironmentName = Environments.Production
            });
            builder.Services.AddLogging();
            builder.Services.ConfigureElarionJson(o => o.TypeInfoResolvers.Add(PostgreSqlClientEventTestContext.Default));
            ElarionComposition.Compose(builder, elarion => elarion.UsePostgreSql(connectionString), static elarion => {
                AddTopics(elarion.Services);
                PostgreSqlClientEventsPackageDefaults.Register(elarion);
            }, static (services, validate) => services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));

            var host = builder.Build();
            return await ListenAsync(host.Services, new HostOwner(host), cancellationToken);
        }

        private static void AddTopics(IServiceCollection services) {
            services.AddElarionClientEvents(events => events
                .AddTopic<InvoiceChanged>("test.invoiceChanged")
                .AddTopic<NoisyChanged>("test.noisyChanged")
                .AddTopic<TenantInvoiceChanged>("test.tenantInvoiceChanged", t => t.PerTenant()));
        }

        private static async Task<EventNode> ListenAsync(
            IServiceProvider provider, IAsyncDisposable owner, CancellationToken cancellationToken) {
            var listener = provider.GetServices<IHostedService>().OfType<PostgreSqlClientEventListener>().Single();
            await listener.StartAsync(cancellationToken);
            await listener.Listening.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return new EventNode(provider, owner, listener);
        }

        public async ValueTask DisposeAsync() {
            await _listener.StopAsync(CancellationToken.None);
            _listener.Dispose();
            await _owner.DisposeAsync();
        }

        private sealed class HostOwner(IHost host) : IAsyncDisposable {
            public ValueTask DisposeAsync() {
                host.Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}

/// <summary>Registration-shape tests for <c>AddElarionPostgreSqlClientEvents</c>; no database needed.</summary>
public sealed class PostgreSqlClientEventsRegistrationTests {
    private const string ConnectionString = "Host=localhost;Database=elarion;Username=elarion;Password=elarion";

    [Fact]
    public void ReplacesInProcessBroadcasterAndRegistersListener() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionClientEvents();
        services.AddElarionPostgreSqlClientEvents(ConnectionString);

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IClientEventBroadcaster>().Should().BeOfType<PostgreSqlClientEventBroadcaster>();
        provider.GetServices<IHostedService>()
            .Should().ContainSingle(service => service is PostgreSqlClientEventListener);
    }

    [Fact]
    public void IsAuthoritativeRegardlessOfRegistrationOrder() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSqlClientEvents(ConnectionString);
        services.AddElarionClientEvents();

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IClientEventBroadcaster>().Should().BeOfType<PostgreSqlClientEventBroadcaster>();
    }

    [Fact]
    public void ThePackageDefault_OnAHostThatNamesPostgreSql_PutsTheBroadcasterOnTheHostsDataSource() {
        using var host = Compose(elarion => elarion.UsePostgreSql(ConnectionString));

        var broadcaster = host.Services.GetRequiredService<IClientEventBroadcaster>()
            .Should().BeOfType<PostgreSqlClientEventBroadcaster>().Subject;
        broadcaster.DataSource.Should().BeSameAs(host.Services.GetRequiredService<NpgsqlDataSource>());
        host.Services.GetServices<IHostedService>()
            .Should().ContainSingle(service => service is PostgreSqlClientEventListener);
    }

    [Fact]
    public void ThePackageDefault_OnAHostWithoutItsConnectionString_Builds() {
        // The schema export builds the host without the connection string and never starts it: no guard in the host.
        using var host = Compose(elarion => elarion.UsePostgreSql(null));

        host.Services.GetRequiredService<PostgreSqlClientEventOptions>().ChannelName.Should().Be("elarion_client_events");
    }

    [Fact]
    public void ThePackageDefault_OnAHostWithoutPostgreSql_KeepsTheInProcessFanOut() {
        using var host = Compose(elarion => elarion.UseInMemory());

        host.Services.GetRequiredService<IClientEventBroadcaster>()
            .Should().NotBeOfType<PostgreSqlClientEventBroadcaster>();
        host.Services.GetServices<IHostedService>().Should().NotContain(service => service is PostgreSqlClientEventListener);
    }

    [Fact]
    public void AnExplicitCall_AfterThePackageDefault_Wins() {
        using var host = Compose(
            elarion => elarion.UsePostgreSql(ConnectionString),
            services => services.AddElarionPostgreSqlClientEvents(ConnectionString, o => o.ChannelName = "own_channel"));

        host.Services.GetRequiredService<PostgreSqlClientEventOptions>().ChannelName.Should().Be("own_channel");
        host.Services.GetRequiredService<PostgreSqlClientEventBroadcaster>().DataSource
            .Should().NotBeSameAs(host.Services.GetRequiredService<NpgsqlDataSource>());
        host.Services.GetServices<IHostedService>()
            .Should().ContainSingle(service => service is PostgreSqlClientEventListener);
    }

    [Fact]
    public void ABroadcasterTheHostRegisteredBeforehand_IsKept() {
        var own = new RecordingBroadcaster();
        using var host = Compose(
            elarion => {
                elarion.Services.AddSingleton<IClientEventBroadcaster>(own);
                elarion.UsePostgreSql(ConnectionString);
            });

        host.Services.GetRequiredService<IClientEventBroadcaster>().Should().BeSameAs(own);
        host.Services.GetServices<IHostedService>().Should().NotContain(service => service is PostgreSqlClientEventListener);
    }

    // A host composed as the generated AddElarion composes it: the database it names, the client-event runtime a module's
    // generated registration adds, this package's default registration, then what the host registers after AddElarion.
    private static IHost Compose(Action<IElarionBuilder> configure, Action<IServiceCollection>? after = null) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Production
        });
        builder.Services.AddLogging();
        ElarionComposition.Compose(builder, configure, static elarion => {
            elarion.Services.AddElarionClientEvents();
            PostgreSqlClientEventsPackageDefaults.Register(elarion);
        }, static (services, validate) => services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
        after?.Invoke(builder.Services);
        return builder.Build();
    }

    private sealed class RecordingBroadcaster : IClientEventBroadcaster {
        public ValueTask BroadcastAsync(ClientEventEnvelope envelope, CancellationToken ct = default) {
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>The wire form of a scope in the PostgreSQL broadcast; no database needed.</summary>
public sealed class PostgreSqlClientEventPayloadTests {
    private static ClientEventEnvelope Envelope(ClientEventScope scope) {
        return new ClientEventEnvelope {
            Id = Guid.CreateVersion7(),
            Topic = "test.tenantInvoiceChanged",
            Scope = scope,
            Payload = "{}"
        };
    }

    /// <summary>A well-formed notification whose scope kind no build knows yet, as a newer node would send it.</summary>
    internal static string WithUnknownScopeKind() {
        var payload = PostgreSqlClientEventPayload.Serialize(Envelope(ClientEventScope.Tenant("tenant-a")));
        const string known = "\"ScopeKind\":3";
        payload.Should().Contain(known);
        return payload.Replace(known, "\"ScopeKind\":99", StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Spec0085_FR010_TenantScopes_RoundTripThroughTheWireForm(bool inTenant) {
        var scope = inTenant ? ClientEventScope.Tenant("tenant-a") : ClientEventScope.NoTenant;
        var envelope = Envelope(scope);

        var wire = PostgreSqlClientEventPayload.Serialize(envelope);

        PostgreSqlClientEventPayload.TryDeserialize(wire, out var parsed).Should().BeTrue();
        parsed.Should().Be(envelope);
    }

    [Fact]
    public void Spec0085_FR010_TheExistingKindsKeepTheirWireNumbers() {
        // An older node reads these numbers; a renumbering would misroute events during a rolling deployment.
        ((int)ClientEventScopeKind.Global).Should().Be(0);
        ((int)ClientEventScopeKind.User).Should().Be(1);
        ((int)ClientEventScopeKind.Resource).Should().Be(2);
        ((int)ClientEventScopeKind.Tenant).Should().Be(3);
        ((int)ClientEventScopeKind.NoTenant).Should().Be(4);
    }

    [Fact]
    public void Spec0085_FR010_AnUnknownScopeKind_IsRefusedWithoutThrowing() {
        var read = () => PostgreSqlClientEventPayload.TryDeserialize(WithUnknownScopeKind(), out _);

        read.Should().NotThrow().Which.Should().BeFalse();
    }

    [Fact]
    public void Spec0085_FR010_ATenantScopeWithoutItsValue_IsRefusedWithoutThrowing() {
        var wire = PostgreSqlClientEventPayload.Serialize(Envelope(ClientEventScope.Tenant("tenant-a")))
            .Replace("\"ScopeValue\":\"tenant-a\"", "\"ScopeValue\":null", StringComparison.Ordinal);

        PostgreSqlClientEventPayload.TryDeserialize(wire, out _).Should().BeFalse();
    }
}
