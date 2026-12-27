using System.Net;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Elarion.Authorization;
using Elarion.ClientEvents;
using Elarion.ClientEvents.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.ClientEvents;

/// <summary>
/// End-to-end tests for the client-event SSE endpoint over a real Kestrel host: fail-closed subscribe-time
/// authorization (401 unauthenticated; 404 for unknown topics, failed topic requirements, and resource scopes
/// without a passing authorizer — never leaking a topic's existence) and the happy path of a published event
/// arriving as an <c>event:</c>/<c>data:</c> frame.
/// </summary>
public sealed partial class ClientEventEndpointsTests {
    private sealed record InvoiceChanged : IClientEvent {
        public required Guid InvoiceId { get; init; }
    }

    [JsonSerializable(typeof(InvoiceChanged))]
    private sealed partial class EndpointTestContext : JsonSerializerContext;

    private static string SubscriptionsUrl(string subscriptionsJson) {
        return "/events?subscriptions=" + Uri.EscapeDataString(subscriptionsJson);
    }

    [Fact]
    public async Task Subscribe_Unauthenticated_Returns401() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(ct, new FakeCurrentUser("user-1", false));

        var response = await host.Client.GetAsync(
            SubscriptionsUrl("""[{"topic":"test.invoiceChanged"}]"""), ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Subscribe_WithoutSubscriptions_Returns400() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(ct);

        var response = await host.Client.GetAsync("/events", ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Subscribe_MalformedSubscriptions_Returns400() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(ct);

        var response = await host.Client.GetAsync(SubscriptionsUrl("not-json"), ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Subscribe_UnknownTopic_Returns404() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(ct);

        var response = await host.Client.GetAsync(
            SubscriptionsUrl("""[{"topic":"test.doesNotExist"}]"""), ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Subscribe_TopicRequirementDenied_Returns404() {
        // The topic requires a role; the fake authorizer denies. Denial reads as not found, like the
        // feature-gate convention: the topic's existence is what the 404 hides.
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(
            ct,
            configureTopics: events => events.AddTopic<InvoiceChanged>(
                "test.invoiceChanged", t => t.RequireRole("admin")),
            authorizer: new FakeAuthorizer(false));

        var response = await host.Client.GetAsync(
            SubscriptionsUrl("""[{"topic":"test.invoiceChanged"}]"""), ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public void ATopicRegisteredByHand_TakesTheAlternativesOfItsPermission() {
        var services = new ServiceCollection();
        services.AddElarionClientEvents(events => events.AddTopic<InvoiceChanged>("test.invoiceChanged",
            t => t.RequirePermission("invoices", "read", "reports.read", "audit.read").RequirePermission("tenants", "read")));
        using var provider = services.BuildServiceProvider();

        var requirements = provider.GetRequiredService<ClientEventTopicCatalog>().FindByName("test.invoiceChanged")!.Requirements;

        requirements.Permissions.Select(static p => string.Join("|", p.Permissions))
            .Should().Equal("invoices.read|reports.read|audit.read", "tenants.read");
    }

    [Fact]
    public async Task Subscribe_TopicRequirement_WithoutAuthorizer_Returns404() {
        // Requirements beyond "authenticated" with no IAuthorizer registered fail closed.
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(
            ct,
            configureTopics: events => events.AddTopic<InvoiceChanged>(
                "test.invoiceChanged", t => t.RequireRole("admin")));

        var response = await host.Client.GetAsync(
            SubscriptionsUrl("""[{"topic":"test.invoiceChanged"}]"""), ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Subscribe_AuthenticatedOnlyTopic_ConsultsAuthorizer_SoGlobalRulesApply() {
        // Regression (#149): the resolver used to decide "authenticated" itself and skip the IAuthorizer for a
        // topic with no richer requirement — which silently exempted subscriptions from every
        // IGlobalAuthorizationRule (a suspended tenant, a maintenance lockdown). The real ClaimsAuthorizer is
        // used here, with a denying global rule, so the wiring is proven end to end rather than through a stub.
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(
            ct,
            // The default topic declares no permission or role: authenticated-only, the bypassed case.
            configureServices: services => {
                services.AddLogging();
                services.AddElarionAuthorization();
                services.AddElarionGlobalAuthorizationRule<SuspendedTenantRule>();
            });

        var response = await host.Client.GetAsync(
            SubscriptionsUrl("""[{"topic":"test.invoiceChanged"}]"""), ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Subscribe_AuthenticatedOnlyTopic_WithPassingGlobalRule_Subscribes() {
        var ct = TestContext.Current.CancellationToken;
        var probe = new RuleProbe();
        await using var host = await StartAsync(
            ct,
            configureServices: services => {
                services.AddLogging();
                services.AddElarionAuthorization();
                services.AddSingleton(probe);
                services.AddElarionGlobalAuthorizationRule<PassingRule>();
            });

        using var response = await host.Client.GetAsync(
            SubscriptionsUrl("""[{"topic":"test.invoiceChanged"}]"""),
            HttpCompletionOption.ResponseHeadersRead, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        probe.Evaluated.Should().BeTrue();
        // The subscribe path has no request, so a rule sees a null Resource — the documented contract, and the
        // reason a request-shaped rule falls through to its denial here.
        probe.SawNullResource.Should().BeTrue();
        probe.SawAuthenticatedUser.Should().BeTrue();
    }

    [Fact]
    public async Task Subscribe_ResourceScope_WithoutAuthorizer_Returns404() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(ct);

        var response = await host.Client.GetAsync(
            SubscriptionsUrl("""[{"topic":"test.invoiceChanged","resource":"customer:42"}]"""), ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Subscribe_ResourceScope_DeniedByAuthorizer_Returns404() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(
            ct, subscriptionAuthorizer: new FakeSubscriptionAuthorizer("customer:7"));

        var response = await host.Client.GetAsync(
            SubscriptionsUrl("""[{"topic":"test.invoiceChanged","resource":"customer:42"}]"""), ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Subscribe_ResourceScope_AllowAnyResource_SkipsAuthorizerAndDelivers() {
        // The topic declares its resource segment a routing key: no IClientEventSubscriptionAuthorizer is
        // registered and the resource-scoped subscription still opens and receives its events.
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(
            ct,
            configureTopics: events => events.AddTopic<InvoiceChanged>(
                "test.invoiceChanged", t => t.AllowAnyResource()));

        using var response = await host.Client.GetAsync(
            SubscriptionsUrl("""[{"topic":"test.invoiceChanged","resource":"customer:42"}]"""),
            HttpCompletionOption.ResponseHeadersRead, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var connected = await ReadFrameAsync(reader, ct);
        connected.Should().Contain("event: elarion.connected");

        var invoiceId = Guid.CreateVersion7();
        await host.Publisher.PublishAsync(
            new InvoiceChanged { InvoiceId = invoiceId }, ClientEventScope.Resource("customer:42"), ct);

        var frame = await ReadFrameAsync(reader, ct);
        frame.Should().ContainSingle(line => line.StartsWith("data: ") && line.Contains(invoiceId.ToString()));
    }

    [Fact]
    public async Task Subscribe_ResourceScope_AllowAnyResource_StillEnforcesTopicRequirements() {
        // AllowAnyResource opens the resource axis only; the topic's own requirements still gate the
        // subscription (here: a role with no IAuthorizer registered fails closed).
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(
            ct,
            configureTopics: events => events.AddTopic<InvoiceChanged>(
                "test.invoiceChanged", t => t.RequireRole("admin").AllowAnyResource()));

        var response = await host.Client.GetAsync(
            SubscriptionsUrl("""[{"topic":"test.invoiceChanged","resource":"customer:42"}]"""), ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PublishedEvent_ArrivesAsSseFrame_OnUserScope() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(ct);

        using var response = await host.Client.GetAsync(
            SubscriptionsUrl("""[{"topic":"test.invoiceChanged"}]"""),
            HttpCompletionOption.ResponseHeadersRead, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var connected = await ReadFrameAsync(reader, ct);
        connected.Should().Contain("event: elarion.connected");

        var invoiceId = Guid.CreateVersion7();
        await host.Publisher.PublishAsync(
            new InvoiceChanged { InvoiceId = invoiceId }, ClientEventScope.User("user-1"), ct);

        var frame = await ReadFrameAsync(reader, ct);
        frame.Should().ContainSingle(line => line == "event: test.invoiceChanged");
        frame.Should().ContainSingle(line => line.StartsWith("data: ") && line.Contains(invoiceId.ToString()));
    }

    [Fact]
    public async Task PublishedEvent_ForAnotherUser_DoesNotArrive() {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(ct);

        using var response = await host.Client.GetAsync(
            SubscriptionsUrl("""[{"topic":"test.invoiceChanged"}]"""),
            HttpCompletionOption.ResponseHeadersRead, ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var connected = await ReadFrameAsync(reader, ct);
        connected.Should().Contain("event: elarion.connected");

        await host.Publisher.PublishAsync(
            new InvoiceChanged { InvoiceId = Guid.CreateVersion7() }, ClientEventScope.User("someone-else"), ct);
        var globalId = Guid.CreateVersion7();
        await host.Publisher.PublishAsync(
            new InvoiceChanged { InvoiceId = globalId }, ClientEventScope.Global, ct);

        // The next frame is the global event — the foreign user-scoped one was never written to this stream.
        var frame = await ReadFrameAsync(reader, ct);
        frame.Should().ContainSingle(line => line.StartsWith("data: ") && line.Contains(globalId.ToString()));
    }

    [Fact]
    public async Task Spec0085_FR005_PerTenantStream_TakesTheTenantOfTheRequest_NotOneTheClientNames() {
        // The tenant comes from the request scope's tenant context; a "tenant" the client adds to its
        // subscription is not a field of the request and changes nothing.
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(
            ct,
            configureTopics: events => events.AddTopic<InvoiceChanged>("test.invoiceChanged", t => t.PerTenant()),
            configureServices: services => services.AddScoped<ITenantContext>(_ => new FixedTenant("tenant-a")));

        using var response = await host.Client.GetAsync(
            SubscriptionsUrl("""[{"topic":"test.invoiceChanged","tenant":"tenant-b"}]"""),
            HttpCompletionOption.ResponseHeadersRead, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var connected = await ReadFrameAsync(reader, ct);
        connected.Should().Contain("event: elarion.connected");

        await host.Publisher.PublishAsync(
            new InvoiceChanged { InvoiceId = Guid.CreateVersion7() }, ClientEventScope.Tenant("tenant-b"), ct);
        var forA = Guid.CreateVersion7();
        await host.Publisher.PublishAsync(
            new InvoiceChanged { InvoiceId = forA }, ClientEventScope.Tenant("tenant-a"), ct);

        // The next frame is tenant A's event: tenant B's was never written to this stream.
        var frame = await ReadFrameAsync(reader, ct);
        frame.Should().ContainSingle(line => line.StartsWith("data: ") && line.Contains(forA.ToString()));
    }

    private static async Task<List<string>> ReadFrameAsync(StreamReader reader, CancellationToken ct) {
        var lines = new List<string>();
        while (await reader.ReadLineAsync(ct) is { } line) {
            if (line.Length == 0) {
                if (lines.Count > 0) break;
                continue;
            }

            if (line.StartsWith(':')) continue; // comments (connected/keep-alive) are not part of a frame
            lines.Add(line);
        }

        return lines;
    }

    private static async Task<TestHost> StartAsync(
        CancellationToken cancellationToken,
        FakeCurrentUser? user = null,
        Action<ClientEventsBuilder>? configureTopics = null,
        IAuthorizer? authorizer = null,
        IClientEventSubscriptionAuthorizer? subscriptionAuthorizer = null,
        Action<IServiceCollection>? configureServices = null) {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        builder.Services.ConfigureElarionJson(o => o.TypeInfoResolvers.Add(EndpointTestContext.Default));
        builder.Services.AddElarionClientEvents(configureTopics ?? (events =>
            events.AddTopic<InvoiceChanged>("test.invoiceChanged")));
        builder.Services.AddScoped<ICurrentUser>(_ => user ?? new FakeCurrentUser("user-1", true));
        if (authorizer is not null) builder.Services.AddSingleton(authorizer);
        if (subscriptionAuthorizer is not null) builder.Services.AddSingleton(subscriptionAuthorizer);
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        app.MapElarionClientEvents();
        await app.StartAsync(cancellationToken);

        var baseAddress = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var client = new HttpClient { BaseAddress = new Uri(baseAddress) };
        return new TestHost(app, client);
    }

    private sealed class TestHost(WebApplication app, HttpClient client) : IAsyncDisposable {
        public HttpClient Client { get; } = client;

        public IClientEventPublisher Publisher => app.Services.GetRequiredService<IClientEventPublisher>();

        public async ValueTask DisposeAsync() {
            Client.Dispose();
            await app.DisposeAsync();
        }
    }

    private sealed class FakeCurrentUser(string userId, bool isAuthenticated) : ICurrentUser {
        public string UserId { get; } = userId;

        public string? Email => null;

        public IReadOnlyList<string> Roles => [];

        public bool IsAuthenticated { get; } = isAuthenticated;

        public bool IsInRole(string role) {
            return false;
        }
    }

    private sealed class FixedTenant(string tenantId) : ITenantContext {
        public string? TenantId { get; } = tenantId;

        public bool IsSystemScope => false;

        public IDisposable SystemScope() {
            throw new NotSupportedException();
        }

        public IDisposable Scope(string tenantId) {
            throw new NotSupportedException();
        }
    }

    private sealed class FakeAuthorizer(bool allow) : IAuthorizer {
        public ValueTask<AppError?> AuthorizeAsync(
            AuthorizationRequirements requirements, object? resource, CancellationToken ct) {
            return ValueTask.FromResult(allow ? null : AppError.Forbidden("Denied."));
        }

        public ValueTask<AppError?> AuthorizeGateAsync(AuthorizationRequirements requirements, CancellationToken ct) {
            return ValueTask.FromResult(allow ? null : AppError.Forbidden("Denied."));
        }
    }

    /// <summary>Records what a rule observed, resolved from the host's container rather than a static.</summary>
    private sealed class RuleProbe {
        public bool Evaluated { get; private set; }
        public bool SawNullResource { get; private set; }
        public bool SawAuthenticatedUser { get; private set; }

        public void Record(AuthorizationContext context) {
            Evaluated = true;
            SawNullResource = context.Resource is null;
            SawAuthenticatedUser = context.User.IsAuthenticated;
        }
    }

    /// <summary>A cross-cutting rule that passes, recording the context it was handed.</summary>
    private sealed class PassingRule(RuleProbe probe) : IGlobalAuthorizationRule {
        public ValueTask<AppError?> EvaluateAsync(AuthorizationContext context, CancellationToken ct) {
            probe.Record(context);
            return ValueTask.FromResult<AppError?>(null);
        }
    }

    /// <summary>A cross-cutting rule that denies every authorized operation — the suspended-tenant shape.</summary>
    private sealed class SuspendedTenantRule : IGlobalAuthorizationRule {
        public ValueTask<AppError?> EvaluateAsync(AuthorizationContext context, CancellationToken ct) {
            return ValueTask.FromResult<AppError?>(AppError.Forbidden("This workspace is suspended."));
        }
    }

    private sealed class FakeSubscriptionAuthorizer(string allowedResource) : IClientEventSubscriptionAuthorizer {
        public ValueTask<bool> AuthorizeAsync(ClientEventSubscription subscription, CancellationToken ct) {
            return ValueTask.FromResult(subscription.Scope.Value == allowedResource);
        }
    }
}
