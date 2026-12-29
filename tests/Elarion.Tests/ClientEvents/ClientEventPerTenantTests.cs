using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Elarion.ClientEvents;
using Elarion.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.ClientEvents;

/// <summary>
/// Spec 0085, client events per tenant, on one node: the two tenant scopes, the resolver that derives a
/// subscriber's tenant from the scope's tenant context (never from the request), the publisher's refusals,
/// delivery to exactly the right tenant, interest, and the refused pair of per tenant and any resource.
/// </summary>
public sealed partial class ClientEventPerTenantTests {
    private const string PerTenantTopic = "test.invoiceChanged";
    private const string SharedTopic = "test.noticeChanged";
    private const string AllTenants = "invoices.allTenants";

    private sealed record InvoiceChanged : IClientEvent {
        public required Guid InvoiceId { get; init; }
    }

    private sealed record NoticeChanged : IClientEvent {
        public required Guid NoticeId { get; init; }
    }

    [JsonSerializable(typeof(InvoiceChanged))]
    [JsonSerializable(typeof(NoticeChanged))]
    private sealed partial class PerTenantTestContext : JsonSerializerContext;

    private static void DefaultTopics(ClientEventsBuilder events) {
        events
            .AddTopic<InvoiceChanged>(PerTenantTopic, static topic => topic.PerTenant())
            .AddTopic<NoticeChanged>(SharedTopic);
    }

    private static void TopicsThatAskForAllTenants(ClientEventsBuilder events) {
        events
            .AddTopic<InvoiceChanged>(PerTenantTopic, static topic => topic.PerTenant(AllTenants))
            .AddTopic<NoticeChanged>(SharedTopic);
    }

    /// <summary>
    /// A host whose scopes each carry one caller: the user, and the tenant the claim resolver would find, through
    /// the real <see cref="TenantContext"/>. Without <paramref name="multiTenancy"/> no tenant context is
    /// registered at all, as in a host that never added tenant scoping.
    /// </summary>
    private static ServiceProvider BuildProvider(
        bool multiTenancy = true,
        Action<ClientEventsBuilder>? configure = null,
        Action<IServiceCollection>? configureServices = null) {
        var services = new ServiceCollection();
        services.ConfigureElarionJson(o => o.TypeInfoResolvers.Add(PerTenantTestContext.Default));
        services.AddElarionClientEvents(configure ?? DefaultTopics);
        services.AddScoped<Caller>();
        services.AddScoped<ICurrentUser>(static sp => sp.GetRequiredService<Caller>());
        if (multiTenancy) {
            services.AddScoped<ITenantResolver>(static sp => sp.GetRequiredService<Caller>());
            services.AddScoped<ITenantContext, TenantContext>();
        }

        configureServices?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static async Task<ClientEventSubscriptionResolution> ResolveAsync(
        IServiceProvider provider,
        string userId,
        string? tenantId,
        IReadOnlyList<ClientEventSubscriptionRequest>? requests = null,
        bool systemScope = false) {
        await using var scope = provider.CreateAsyncScope();
        var caller = scope.ServiceProvider.GetRequiredService<Caller>();
        caller.UserId = userId;
        caller.TenantId = tenantId;
        using var system = systemScope
            ? scope.ServiceProvider.GetRequiredService<ITenantContext>().SystemScope()
            : null;
        return await scope.ServiceProvider.GetRequiredService<ClientEventSubscriptionResolver>().ResolveAsync(
            requests ?? [new ClientEventSubscriptionRequest { Topic = PerTenantTopic }],
            TestContext.Current.CancellationToken);
    }

    private static async Task<ClientEventSubscriptionHandle> SubscribeAsync(
        IServiceProvider provider, string userId, string? tenantId) {
        var resolution = await ResolveAsync(provider, userId, tenantId);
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
    public void Spec0085_FR002_TenantScopes_CompareByKindAndValue_AndRefuseAnEmptyTenant() {
        ClientEventScope.Tenant("a").Should().Be(ClientEventScope.Tenant("a"));
        ClientEventScope.Tenant("a").Should().NotBe(ClientEventScope.Tenant("A"));
        ClientEventScope.Tenant("a").Should().NotBe(ClientEventScope.User("a"));
        ClientEventScope.Tenant("a").Should().NotBe(ClientEventScope.Resource("a"));
        ClientEventScope.Tenant("a").Kind.Should().Be(ClientEventScopeKind.Tenant);
        ClientEventScope.Tenant("a").Value.Should().Be("a");
        ClientEventScope.NoTenant.Kind.Should().Be(ClientEventScopeKind.NoTenant);
        ClientEventScope.NoTenant.Value.Should().BeNull();
        ClientEventScope.NoTenant.Should().NotBe(ClientEventScope.Global);
        ClientEventScope.NoTenant.Should().NotBe(default(ClientEventScope));

        var empty = () => ClientEventScope.Tenant("");
        var missing = () => ClientEventScope.Tenant(null!);
        empty.Should().Throw<ArgumentException>();
        missing.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Spec0085_FR001_PerTenantOption_FlagsTheTopic() {
        await using var provider = BuildProvider();
        var catalog = provider.GetRequiredService<ClientEventTopicCatalog>();

        catalog.FindByName(PerTenantTopic)!.PerTenant.Should().BeTrue();
        catalog.FindByName(SharedTopic)!.PerTenant.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0085_FR003_CallerInTenantA_ObservesTenantAAndOwnUser_NeverGlobal() {
        await using var provider = BuildProvider();

        var resolution = await ResolveAsync(provider, "alice", "tenant-a");

        resolution.Status.Should().Be(ClientEventSubscriptionStatus.Resolved);
        Scopes(resolution).Should().Equal(ClientEventScope.Tenant("tenant-a"), ClientEventScope.User("alice"));
    }

    [Fact]
    public async Task Spec0085_FR003_CallerInTenantB_ObservesTenantB() {
        await using var provider = BuildProvider();

        var resolution = await ResolveAsync(provider, "bob", "tenant-b");

        Scopes(resolution).Should().Equal(ClientEventScope.Tenant("tenant-b"), ClientEventScope.User("bob"));
    }

    [Fact]
    public async Task Spec0085_FR004_CallerInNoTenant_ObservesNoTenant() {
        await using var provider = BuildProvider();

        var resolution = await ResolveAsync(provider, "olga", null);

        Scopes(resolution).Should().Equal(ClientEventScope.NoTenant, ClientEventScope.User("olga"));
    }

    [Fact]
    public async Task Spec0085_FR004_CallerInTheSystemScope_ObservesNoTenant() {
        await using var provider = BuildProvider();

        // The system scope spans every tenant; it counts as in none even when a tenant would resolve.
        var resolution = await ResolveAsync(provider, "olga", "tenant-a", systemScope: true);

        Scopes(resolution).Should().Equal(ClientEventScope.NoTenant, ClientEventScope.User("olga"));
    }

    [Fact]
    public async Task Spec0085_FR009_HostWithoutMultiTenancy_ObservesNoTenant() {
        await using var provider = BuildProvider(multiTenancy: false);

        var resolution = await ResolveAsync(provider, "alice", "tenant-a");

        Scopes(resolution).Should().Equal(ClientEventScope.NoTenant, ClientEventScope.User("alice"));
    }

    [Fact]
    public async Task Spec0085_FR014_InNoTenant_ATopicThatAsksForAPermission_IsSilentWithoutIt_AndTheOtherTopicsGoOn() {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = BuildProvider(configure: TopicsThatAskForAllTenants, configureServices: static services =>
            services.AddScoped<IPermissionChecker>(static sp => new HolderOnly(sp.GetRequiredService<ICurrentUser>(), "olga", AllTenants)));
        ClientEventSubscriptionRequest[] both = [
            new() { Topic = PerTenantTopic }, new() { Topic = SharedTopic }
        ];

        var rita = await ResolveAsync(provider, "rita", null, both);
        rita.Status.Should().Be(ClientEventSubscriptionStatus.Resolved, "a refusal would end the stream for every topic of the request");
        rita.Subscriptions.Select(static s => (s.Topic, s.Scope)).Should().Equal((PerTenantTopic, ClientEventScope.User("rita")),
            (SharedTopic, ClientEventScope.Global), (SharedTopic, ClientEventScope.User("rita")));
        Scopes(await ResolveAsync(provider, "olga", null)).Should().Equal(ClientEventScope.NoTenant, ClientEventScope.User("olga"));
        // In a tenant the permission changes nothing, and a stream the application opens in the system scope is its own.
        foreach (var user in new[] { "rita", "olga" })
            Scopes(await ResolveAsync(provider, user, "tenant-a")).Should().Equal(ClientEventScope.Tenant("tenant-a"), ClientEventScope.User(user));
        Scopes(await ResolveAsync(provider, "rita", null, systemScope: true)).Should().Contain(ClientEventScope.NoTenant);

        var publisher = provider.GetRequiredService<IClientEventPublisher>();
        using var silent = provider.GetRequiredService<IClientEventSubscriptionSource>().Subscribe(rita.Subscriptions);
        using var told = await SubscribeAsync(provider, "olga", null);
        await publisher.PublishAsync(new InvoiceChanged { InvoiceId = Guid.CreateVersion7() }, ClientEventScope.NoTenant, ct);
        Drain(silent).Should().BeEmpty();
        Drain(told).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0085_FR014_WithoutAChecker_NobodyHoldsThePermission_AndAHostWithoutTenants_AsksNobody() {
        await using var tenants = BuildProvider(configure: TopicsThatAskForAllTenants);
        await using var none = BuildProvider(false, TopicsThatAskForAllTenants);

        Scopes(await ResolveAsync(tenants, "rita", null)).Should().Equal(ClientEventScope.User("rita"));
        Scopes(await ResolveAsync(none, "rita", null)).Should().Equal(ClientEventScope.NoTenant, ClientEventScope.User("rita"));
        tenants.GetRequiredService<ClientEventTopicCatalog>().FindByName(PerTenantTopic)!.AllTenantsPermission.Should().Be(AllTenants);
    }

    [Fact]
    public async Task Spec0085_FR014_ACallerWithoutAUserId_WhoIsLeftWithNothingToObserve_IsAnsweredNotFound() {
        await using var provider = BuildProvider(configure: TopicsThatAskForAllTenants, configureServices: static services =>
            services.AddScoped<ICurrentUser, Nameless>());

        (await ResolveAsync(provider, "", null)).Status.Should().Be(ClientEventSubscriptionStatus.NotFound);
        var both = await ResolveAsync(provider, "", null, [new() { Topic = PerTenantTopic }, new() { Topic = SharedTopic }]);
        Scopes(both).Should().Equal(ClientEventScope.Global);
    }

    [Fact]
    public async Task Spec0085_FR005_TenantLikeResource_WithoutAuthorizer_IsRefusedAsBefore() {
        await using var provider = BuildProvider();

        var resolution = await ResolveAsync(provider, "alice", "tenant-a",
            [new ClientEventSubscriptionRequest { Topic = PerTenantTopic, Resource = "tenant-b" }]);

        resolution.Status.Should().Be(ClientEventSubscriptionStatus.NotFound);
    }

    [Fact]
    public async Task Spec0085_FR005_TenantLikeResource_ApprovedByAuthorizer_StaysAResourceScope() {
        await using var provider = BuildProvider(configureServices: static services =>
            services.AddSingleton<IClientEventSubscriptionAuthorizer>(new ApproveAll()));

        var resolution = await ResolveAsync(provider, "alice", "tenant-a",
            [new ClientEventSubscriptionRequest { Topic = PerTenantTopic, Resource = "tenant-b" }]);

        resolution.Status.Should().Be(ClientEventSubscriptionStatus.Resolved);
        Scopes(resolution).Should().Equal(ClientEventScope.Resource("tenant-b"));
    }

    [Fact]
    public async Task Spec0085_FR011_TopicNotPerTenant_ResolvesGlobalAsBefore_EvenInATenant() {
        await using var provider = BuildProvider();

        var resolution = await ResolveAsync(provider, "alice", "tenant-a",
            [new ClientEventSubscriptionRequest { Topic = SharedTopic }]);

        Scopes(resolution).Should().Equal(ClientEventScope.Global, ClientEventScope.User("alice"));
    }

    [Fact]
    public async Task Spec0085_FR012_PerTenantTopic_StillChecksItsRequirementsAtSubscribe() {
        await using var provider = BuildProvider(
            configure: static events => events.AddTopic<InvoiceChanged>(
                PerTenantTopic, static topic => topic.PerTenant().RequirePermission("invoices", "read")),
            configureServices: static services => services.AddSingleton<IAuthorizer>(new DenyAll()));

        var resolution = await ResolveAsync(provider, "alice", "tenant-a");

        resolution.Status.Should().Be(ClientEventSubscriptionStatus.NotFound);
    }

    [Fact]
    public async Task Spec0085_FR006_GlobalPublishOnPerTenantTopic_IsRefused_NamingTheTopicAndItsScopes() {
        await using var provider = BuildProvider();
        var publisher = provider.GetRequiredService<IClientEventPublisher>();

        var publish = async () => await publisher.PublishAsync(
            new InvoiceChanged { InvoiceId = Guid.CreateVersion7() }, ClientEventScope.Global,
            TestContext.Current.CancellationToken);

        (await publish.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*'{PerTenantTopic}' is per tenant*ClientEventScope.Tenant(tenantId)*ClientEventScope.NoTenant*");
    }

    [Fact]
    public async Task Spec0085_FR007_TenantPublishOnTopicNotPerTenant_IsRefused_NamingTheTopic() {
        await using var provider = BuildProvider();
        var publisher = provider.GetRequiredService<IClientEventPublisher>();
        var ct = TestContext.Current.CancellationToken;

        var forTenant = async () => await publisher.PublishAsync(
            new NoticeChanged { NoticeId = Guid.CreateVersion7() }, ClientEventScope.Tenant("tenant-a"), ct);
        var forNoTenant = async () => await publisher.PublishAsync(
            new NoticeChanged { NoticeId = Guid.CreateVersion7() }, ClientEventScope.NoTenant, ct);

        (await forTenant.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*'{SharedTopic}' is not per tenant*ClientEventScope.Tenant(…)*[PerTenant]*Global, User or Resource*");
        (await forNoTenant.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*'{SharedTopic}' is not per tenant*ClientEventScope.NoTenant*");
    }

    [Fact]
    public async Task Spec0085_FR003_FR004_EachPublishReachesExactlyTheSubscribersOfItsTenant() {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = BuildProvider();
        var publisher = provider.GetRequiredService<IClientEventPublisher>();
        using var alice = await SubscribeAsync(provider, "alice", "tenant-a");
        using var bob = await SubscribeAsync(provider, "bob", "tenant-b");
        using var olga = await SubscribeAsync(provider, "olga", null);

        var forA = Guid.CreateVersion7();
        var forB = Guid.CreateVersion7();
        var forNone = Guid.CreateVersion7();
        await publisher.PublishAsync(new InvoiceChanged { InvoiceId = forA }, ClientEventScope.Tenant("tenant-a"), ct);
        await publisher.PublishAsync(new InvoiceChanged { InvoiceId = forB }, ClientEventScope.Tenant("tenant-b"), ct);
        await publisher.PublishAsync(new InvoiceChanged { InvoiceId = forNone }, ClientEventScope.NoTenant, ct);

        Drain(alice).Should().ContainSingle().Which.Should().Contain(forA.ToString());
        Drain(bob).Should().ContainSingle().Which.Should().Contain(forB.ToString());
        Drain(olga).Should().ContainSingle().Which.Should().Contain(forNone.ToString());

        // A user-scoped publish on a per-tenant topic still reaches its user, and only them.
        var forBob = Guid.CreateVersion7();
        await publisher.PublishAsync(new InvoiceChanged { InvoiceId = forBob }, ClientEventScope.User("bob"), ct);

        Drain(bob).Should().ContainSingle().Which.Should().Contain(forBob.ToString());
        Drain(alice).Should().BeEmpty();
        Drain(olga).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0085_FR010_Interest_AnswersForTheTenantScopes() {
        await using var provider = BuildProvider();
        var interest = provider.GetRequiredService<IClientEventInterest>();
        using var alice = await SubscribeAsync(provider, "alice", "tenant-a");
        using var olga = await SubscribeAsync(provider, "olga", null);

        interest.HasSubscribers(PerTenantTopic, ClientEventScope.Tenant("tenant-a")).Should().BeTrue();
        interest.HasSubscribers(PerTenantTopic, ClientEventScope.NoTenant).Should().BeTrue();
        interest.HasSubscribers(PerTenantTopic, ClientEventScope.Tenant("tenant-b")).Should().BeFalse();
        interest.HasSubscribers(PerTenantTopic, ClientEventScope.Global).Should().BeFalse();
    }

    [Fact]
    public void Spec0085_FR008_PerTenantWithAllowAnyResource_InTheOptions_IsRefusedAtStart() {
        var services = new ServiceCollection();

        var register = () => services.AddElarionClientEvents(static events => events.AddTopic<InvoiceChanged>(
            "test.leaky", static topic => topic.PerTenant().AllowAnyResource()));

        register.Should().Throw<InvalidOperationException>()
            .WithMessage("*'test.leaky' is declared per tenant and also allows any resource*");
    }

    [Fact]
    public void Spec0085_FR008_PerTenantWithAllowAnyResource_IsRefusedByTheCatalog() {
        var topic = new ClientEventTopic {
            Name = "test.leaky",
            EventType = typeof(InvoiceChanged),
            Requirements = new AuthorizationRequirements(false, true, [], [], [], [], []),
            PerTenant = true,
            AllowAnyResource = true
        };

        var compose = () => new ClientEventTopicCatalog([topic]);

        compose.Should().Throw<InvalidOperationException>().WithMessage("*'test.leaky'*");
    }

    /// <summary>The caller of one scope: its user, and the tenant the claim resolver would find for it.</summary>
    private sealed class Caller : ICurrentUser, ITenantResolver {
        public string? TenantId { get; set; }

        public string UserId { get; set; } = "";

        public string? Email => null;

        public IReadOnlyList<string> Roles => [];

        public bool IsAuthenticated => UserId.Length > 0;

        public bool IsInRole(string role) {
            return false;
        }

        public string? Resolve() {
            return TenantId;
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

    /// <summary>One user holds one permission.</summary>
    private sealed class HolderOnly(ICurrentUser user, string holder, string permission) : IPermissionChecker {
        public bool Holds(string asked) {
            return user.UserId == holder && asked == permission;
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
