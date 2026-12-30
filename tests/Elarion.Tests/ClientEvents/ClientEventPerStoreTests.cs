using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Stores;
using Elarion.ClientEvents;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.ClientEvents;

/// <summary>
/// Spec 0085, client events per store, on one node: the scopes of a store, the resolver that takes a subscriber's store from its
/// scope (never from the request), the publisher's refusals, delivery to exactly the right store, interest, and the refused pair of
/// per store and any resource.
/// </summary>
public sealed partial class ClientEventPerStoreTests {
    private const string PerStoreTopic = "test.invoiceChanged";
    private const string SharedTopic = "test.noticeChanged";

    private static readonly StoreScope A = StoreScope.Of("tenant-a");
    private static readonly StoreScope B = StoreScope.Of("tenant-b");

    private sealed record InvoiceChanged : IClientEvent {
        public required Guid InvoiceId { get; init; }
    }

    private sealed record NoticeChanged : IClientEvent {
        public required Guid NoticeId { get; init; }
    }

    [JsonSerializable(typeof(InvoiceChanged))]
    [JsonSerializable(typeof(NoticeChanged))]
    private sealed partial class PerStoreTestContext : JsonSerializerContext;

    private static void DefaultTopics(ClientEventsBuilder events) {
        events
            .AddTopic<InvoiceChanged>(PerStoreTopic, static topic => topic.PerStore())
            .AddTopic<NoticeChanged>(SharedTopic);
    }

    /// <summary>
    /// A host whose scopes say who the caller is and which store they are in. Without <paramref name="severalStores"/> nothing says
    /// the latter, as in a host with one database.
    /// </summary>
    private static ServiceProvider BuildProvider(
        bool severalStores = true,
        Action<ClientEventsBuilder>? configure = null,
        Action<IServiceCollection>? configureServices = null) {
        var services = new ServiceCollection();
        services.ConfigureElarionJson(o => o.TypeInfoResolvers.Add(PerStoreTestContext.Default));
        services.AddElarionClientEvents(configure ?? DefaultTopics);
        services.AddScoped<Caller>();
        services.AddScoped<ICurrentUser>(static sp => sp.GetRequiredService<Caller>());
        if (severalStores) services.AddScoped<IScopeStore>(static sp => sp.GetRequiredService<Caller>());

        configureServices?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static async Task<ClientEventSubscriptionResolution> ResolveAsync(
        IServiceProvider provider,
        string userId,
        StoreScope store,
        IReadOnlyList<ClientEventSubscriptionRequest>? requests = null) {
        await using var scope = provider.CreateAsyncScope();
        var caller = scope.ServiceProvider.GetRequiredService<Caller>();
        caller.UserId = userId;
        caller.Current = store;
        return await scope.ServiceProvider.GetRequiredService<ClientEventSubscriptionResolver>().ResolveAsync(
            requests ?? [new ClientEventSubscriptionRequest { Topic = PerStoreTopic }],
            TestContext.Current.CancellationToken);
    }

    private static async Task<ClientEventSubscriptionHandle> SubscribeAsync(
        IServiceProvider provider, string userId, StoreScope store) {
        var resolution = await ResolveAsync(provider, userId, store);
        resolution.Status.Should().Be(ClientEventSubscriptionStatus.Resolved);
        return provider.GetRequiredService<IClientEventSubscriptionSource>().Subscribe(resolution.Subscriptions);
    }

    private static List<ClientEventScope> Scopes(ClientEventSubscriptionResolution resolution) {
        return [.. resolution.Subscriptions.Select(static s => s.Scope)];
    }

    private static List<string> Drain(ClientEventSubscriptionHandle handle) {
        var payloads = new List<string>();
        while (handle.Events.TryRead(out var envelope)) payloads.Add(envelope.Payload);
        return payloads;
    }

    [Fact]
    public void Spec0085_FR002_TheScopesOfStores_CompareByKindAndValue_AndRefuseAnEmptyKey() {
        ClientEventScope.Store("a").Should().Be(ClientEventScope.Store("a"));
        ClientEventScope.Store("a").Should().NotBe(ClientEventScope.Store("A"));
        ClientEventScope.Store("a").Should().NotBe(ClientEventScope.User("a"));
        ClientEventScope.Store("a").Should().NotBe(ClientEventScope.Resource("a"));
        ClientEventScope.Store("a").Kind.Should().Be(ClientEventScopeKind.Store);
        ClientEventScope.Store("a").Value.Should().Be("a");
        ClientEventScope.OwnStore.Kind.Should().Be(ClientEventScopeKind.OwnStore);
        ClientEventScope.OwnStore.Value.Should().BeNull();
        ClientEventScope.OwnStore.Should().NotBe(ClientEventScope.Global);
        ClientEventScope.OwnStore.Should().NotBe(default(ClientEventScope));

        var empty = () => ClientEventScope.Store("");
        var missing = () => ClientEventScope.Store(null!);
        empty.Should().Throw<ArgumentException>();
        missing.Should().Throw<ArgumentException>();

        ClientEventScope.InStore(A).Should().Be(ClientEventScope.Store("tenant-a"));
        ClientEventScope.InStore(StoreScope.Own).Should().Be(ClientEventScope.OwnStore);
        ClientEventScope.InStore(StoreScope.Only).Should().Be(ClientEventScope.OwnStore);
        var none = () => ClientEventScope.InStore(StoreScope.None);
        none.Should().Throw<ArgumentException>("nobody is in no store");
    }

    [Fact]
    public async Task Spec0085_FR001_PerStoreOption_FlagsTheTopic() {
        await using var provider = BuildProvider();
        var catalog = provider.GetRequiredService<ClientEventTopicCatalog>();

        catalog.FindByName(PerStoreTopic)!.PerStore.Should().BeTrue();
        catalog.FindByName(SharedTopic)!.PerStore.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0085_FR003_CallerInOneStore_ObservesItAndOwnUser_NeverGlobal() {
        await using var provider = BuildProvider();

        var resolution = await ResolveAsync(provider, "alice", A);

        resolution.Status.Should().Be(ClientEventSubscriptionStatus.Resolved);
        Scopes(resolution).Should().Equal(ClientEventScope.Store("tenant-a"), ClientEventScope.User("alice"));
    }

    [Fact]
    public async Task Spec0085_FR003_CallerInAnotherStore_ObservesThatOne() {
        await using var provider = BuildProvider();

        var resolution = await ResolveAsync(provider, "bob", B);

        Scopes(resolution).Should().Equal(ClientEventScope.Store("tenant-b"), ClientEventScope.User("bob"));
    }

    [Fact]
    public async Task Spec0085_FR004_CallerInTheApplicationsOwnStore_ObservesThatStore() {
        await using var provider = BuildProvider();

        var resolution = await ResolveAsync(provider, "olga", StoreScope.Own);

        Scopes(resolution).Should().Equal(ClientEventScope.OwnStore, ClientEventScope.User("olga"));
    }

    [Fact]
    public async Task Spec0085_FR009_HostWithOneDatabase_ObservesItsOnlyStore() {
        await using var provider = BuildProvider(severalStores: false);

        var resolution = await ResolveAsync(provider, "alice", A);

        Scopes(resolution).Should().Equal(ClientEventScope.OwnStore, ClientEventScope.User("alice"));
    }

    [Fact]
    public async Task Spec0085_FR014_ACallerInNoStore_IsToldNothing_AndTheOtherTopicsOfTheStreamGoOn() {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = BuildProvider();

        var rita = await ResolveAsync(provider, "rita", StoreScope.None, [new() { Topic = PerStoreTopic }, new() { Topic = SharedTopic }]);

        rita.Status.Should().Be(ClientEventSubscriptionStatus.Resolved, "a refusal would end the stream for every topic of the request");
        rita.Subscriptions.Select(static s => (s.Topic, s.Scope)).Should().Equal((PerStoreTopic, ClientEventScope.User("rita")),
            (SharedTopic, ClientEventScope.Global), (SharedTopic, ClientEventScope.User("rita")));
        var publisher = provider.GetRequiredService<IClientEventPublisher>();
        using var silent = provider.GetRequiredService<IClientEventSubscriptionSource>().Subscribe(rita.Subscriptions);
        await publisher.PublishAsync(new InvoiceChanged { InvoiceId = Guid.CreateVersion7() }, ClientEventScope.OwnStore, ct);
        await publisher.PublishAsync(new InvoiceChanged { InvoiceId = Guid.CreateVersion7() }, ClientEventScope.Store("tenant-a"), ct);
        Drain(silent).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0085_FR014_ACallerWithoutAUserId_WhoIsLeftWithNothingToObserve_IsAnsweredNotFound() {
        await using var provider = BuildProvider(configureServices: static services => services.AddScoped<ICurrentUser, Nameless>());

        (await ResolveAsync(provider, "", StoreScope.None)).Status.Should().Be(ClientEventSubscriptionStatus.NotFound);
        var both = await ResolveAsync(provider, "", StoreScope.None, [new() { Topic = PerStoreTopic }, new() { Topic = SharedTopic }]);
        Scopes(both).Should().Equal(ClientEventScope.Global);
    }

    [Fact]
    public async Task Spec0085_FR005_AResourceNamedLikeAStore_WithoutAuthorizer_IsRefusedAsBefore() {
        await using var provider = BuildProvider();

        var resolution = await ResolveAsync(provider, "alice", A,
            [new ClientEventSubscriptionRequest { Topic = PerStoreTopic, Resource = "tenant-b" }]);

        resolution.Status.Should().Be(ClientEventSubscriptionStatus.NotFound);
    }

    [Fact]
    public async Task Spec0085_FR005_AResourceNamedLikeAStore_ApprovedByAuthorizer_StaysAResourceScope() {
        await using var provider = BuildProvider(configureServices: static services =>
            services.AddSingleton<IClientEventSubscriptionAuthorizer>(new ApproveAll()));

        var resolution = await ResolveAsync(provider, "alice", A,
            [new ClientEventSubscriptionRequest { Topic = PerStoreTopic, Resource = "tenant-b" }]);

        resolution.Status.Should().Be(ClientEventSubscriptionStatus.Resolved);
        Scopes(resolution).Should().Equal(ClientEventScope.Resource("tenant-b"));
    }

    [Fact]
    public async Task Spec0085_FR011_TopicNotPerStore_ResolvesGlobalAsBefore_WhateverTheStore() {
        await using var provider = BuildProvider();

        var resolution = await ResolveAsync(provider, "alice", A,
            [new ClientEventSubscriptionRequest { Topic = SharedTopic }]);

        Scopes(resolution).Should().Equal(ClientEventScope.Global, ClientEventScope.User("alice"));
    }

    [Fact]
    public async Task Spec0085_FR012_PerStoreTopic_StillChecksItsRequirementsAtSubscribe() {
        await using var provider = BuildProvider(
            configure: static events => events.AddTopic<InvoiceChanged>(
                PerStoreTopic, static topic => topic.PerStore().RequirePermission("invoices", "read")),
            configureServices: static services => services.AddSingleton<IAuthorizer>(new DenyAll()));

        var resolution = await ResolveAsync(provider, "alice", A);

        resolution.Status.Should().Be(ClientEventSubscriptionStatus.NotFound);
    }

    [Fact]
    public async Task Spec0085_FR006_GlobalPublishOnPerStoreTopic_IsRefused_NamingTheTopicAndItsScopes() {
        await using var provider = BuildProvider();
        var publisher = provider.GetRequiredService<IClientEventPublisher>();

        var publish = async () => await publisher.PublishAsync(
            new InvoiceChanged { InvoiceId = Guid.CreateVersion7() }, ClientEventScope.Global,
            TestContext.Current.CancellationToken);

        (await publish.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*'{PerStoreTopic}' is per store*ClientEventScope.InStore(StoreScope.In(services))*");
    }

    [Fact]
    public async Task Spec0085_FR007_PublishForAStoreOnTopicNotPerStore_IsRefused_NamingTheTopic() {
        await using var provider = BuildProvider();
        var publisher = provider.GetRequiredService<IClientEventPublisher>();
        var ct = TestContext.Current.CancellationToken;

        var forStore = async () => await publisher.PublishAsync(
            new NoticeChanged { NoticeId = Guid.CreateVersion7() }, ClientEventScope.Store("tenant-a"), ct);
        var forOwnStore = async () => await publisher.PublishAsync(
            new NoticeChanged { NoticeId = Guid.CreateVersion7() }, ClientEventScope.OwnStore, ct);

        (await forStore.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*'{SharedTopic}' is not per store*ClientEventScope.Store(…)*[PerStore]*Global, User or Resource*");
        (await forOwnStore.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*'{SharedTopic}' is not per store*ClientEventScope.OwnStore*");
    }

    [Fact]
    public async Task Spec0085_FR003_FR004_EachPublishReachesExactlyTheSubscribersOfItsStore() {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = BuildProvider();
        var publisher = provider.GetRequiredService<IClientEventPublisher>();
        using var alice = await SubscribeAsync(provider, "alice", A);
        using var bob = await SubscribeAsync(provider, "bob", B);
        using var olga = await SubscribeAsync(provider, "olga", StoreScope.Own);

        var forA = Guid.CreateVersion7();
        var forB = Guid.CreateVersion7();
        var forNone = Guid.CreateVersion7();
        await publisher.PublishAsync(new InvoiceChanged { InvoiceId = forA }, ClientEventScope.Store("tenant-a"), ct);
        await publisher.PublishAsync(new InvoiceChanged { InvoiceId = forB }, ClientEventScope.Store("tenant-b"), ct);
        await publisher.PublishAsync(new InvoiceChanged { InvoiceId = forNone }, ClientEventScope.OwnStore, ct);

        Drain(alice).Should().ContainSingle().Which.Should().Contain(forA.ToString());
        Drain(bob).Should().ContainSingle().Which.Should().Contain(forB.ToString());
        Drain(olga).Should().ContainSingle().Which.Should().Contain(forNone.ToString());

        // A user-scoped publish on a per-store topic still reaches its user, and only them.
        var forBob = Guid.CreateVersion7();
        await publisher.PublishAsync(new InvoiceChanged { InvoiceId = forBob }, ClientEventScope.User("bob"), ct);

        Drain(bob).Should().ContainSingle().Which.Should().Contain(forBob.ToString());
        Drain(alice).Should().BeEmpty();
        Drain(olga).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0085_FR010_Interest_AnswersForTheStores() {
        await using var provider = BuildProvider();
        var interest = provider.GetRequiredService<IClientEventInterest>();
        using var alice = await SubscribeAsync(provider, "alice", A);
        using var olga = await SubscribeAsync(provider, "olga", StoreScope.Own);

        interest.HasSubscribers(PerStoreTopic, ClientEventScope.Store("tenant-a")).Should().BeTrue();
        interest.HasSubscribers(PerStoreTopic, ClientEventScope.OwnStore).Should().BeTrue();
        interest.HasSubscribers(PerStoreTopic, ClientEventScope.Store("tenant-b")).Should().BeFalse();
        interest.HasSubscribers(PerStoreTopic, ClientEventScope.Global).Should().BeFalse();
    }

    [Fact]
    public void Spec0085_FR008_PerStoreWithAllowAnyResource_InTheOptions_IsRefusedAtStart() {
        var services = new ServiceCollection();

        var register = () => services.AddElarionClientEvents(static events => events.AddTopic<InvoiceChanged>(
            "test.leaky", static topic => topic.PerStore().AllowAnyResource()));

        register.Should().Throw<InvalidOperationException>()
            .WithMessage("*'test.leaky' is declared per store and also allows any resource*");
    }

    [Fact]
    public void Spec0085_FR008_PerStoreWithAllowAnyResource_IsRefusedByTheCatalog() {
        var topic = new ClientEventTopic {
            Name = "test.leaky",
            EventType = typeof(InvoiceChanged),
            Requirements = new AuthorizationRequirements(false, true, [], [], [], [], []),
            PerStore = true,
            AllowAnyResource = true
        };

        var compose = () => new ClientEventTopicCatalog([topic]);

        compose.Should().Throw<InvalidOperationException>().WithMessage("*'test.leaky'*");
    }

    /// <summary>The caller of one scope: its user, and the store the scope is in.</summary>
    private sealed class Caller : ICurrentUser, IScopeStore {
        public StoreScope Current { get; set; }

        public string UserId { get; set; } = "";

        public string? Email => null;

        public IReadOnlyList<string> Roles => [];

        public bool IsAuthenticated => UserId.Length > 0;

        public bool IsInRole(string role) {
            return false;
        }
    }

    /// <summary>A signed-in caller whose sign-in carries no user id, such as a service account's.</summary>
    private sealed class Nameless : ICurrentUser {
        public string UserId => "";

        public string? Email => null;

        public IReadOnlyList<string> Roles => [];

        public bool IsAuthenticated => true;

        public bool IsInRole(string role) {
            return false;
        }
    }

    private sealed class ApproveAll : IClientEventSubscriptionAuthorizer {
        public ValueTask<bool> AuthorizeAsync(ClientEventSubscription subscription, CancellationToken ct) {
            return ValueTask.FromResult(true);
        }
    }

    private sealed class DenyAll : IAuthorizer {
        public ValueTask<AppError?> AuthorizeAsync(
            AuthorizationRequirements requirements, object? resource, CancellationToken ct) {
            return ValueTask.FromResult<AppError?>(AppError.Forbidden("Denied."));
        }

        public ValueTask<AppError?> AuthorizeGateAsync(AuthorizationRequirements requirements, CancellationToken ct) {
            return ValueTask.FromResult<AppError?>(AppError.Forbidden("Denied."));
        }
    }
}
