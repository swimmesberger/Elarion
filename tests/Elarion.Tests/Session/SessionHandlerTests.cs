using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Features;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Serialization;
using Elarion.Identity;
using Elarion.Session;
using Microsoft.Extensions.DependencyInjection;
using Elarion.Tests.Features;
using Elarion.Tests.WayIn;
using Xunit;

namespace Elarion.Tests.Session;

public sealed class SessionHandlerTests {
    [Fact]
    public async Task HandleAsync_ProjectsModulesFlagsVariantsAndGrants() {
        var manifest = new ClientCapabilityManifest {
            Modules = [
                new ClientModuleManifest { Name = "Billing", Enabled = true },
                new ClientModuleManifest { Name = "Experiments", Enabled = false }
            ]
        };
        var user = new FakeCurrentUser {
            UserId = "u-123",
            IsAuthenticated = true,
            Roles = ["admin"],
            Claims = { ["permission"] = ["billing.write"] }
        };
        // The catalog holds only enabled modules' flags (a disabled module registers none), and only the
        // ExposeToClient ones reach the wire.
        var catalog = new StubFeatureFlagCatalog(
            StubFeatureFlagCatalog.Flag("new-checkout", "Billing"),
            StubFeatureFlagCatalog.Flag("forecast", "Billing"),
            StubFeatureFlagCatalog.Flag("internal-only", "Billing", expose: false));
        var flags = new StubFeatureFlagService(("new-checkout", true), ("forecast", true), ("internal-only", true)) {
            Variants = { ["forecast"] = "neural" }
        };

        var handler = new SessionHandler(user, manifest, new AuthorizationOptions(), catalog, flags);
        var result = await handler.HandleAsync(new SessionRequest(), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        var response = result.Value!;
        response.User.Id.Should().Be("u-123");
        response.User.IsAuthenticated.Should().BeTrue();
        response.User.Roles.Should().ContainSingle().Which.Should().Be("admin");
        response.User.Permissions.Should().ContainSingle().Which.Should().Be("billing.write");

        response.Modules.Should().Contain("Billing", true);
        response.Modules.Should().Contain("Experiments", false);

        // Only client-exposed catalog flags are evaluated; an internal flag never reaches the wire.
        response.Flags.Should().Contain("new-checkout", true);
        response.Flags.Should().Contain("forecast", true);
        response.Flags.Should().NotContainKey("internal-only");
        flags.Queried.Should().NotContain("internal-only");

        // A feature resolves a variant only when the variant accessor returns one; a boolean flag does not.
        response.Variants.Should().Contain("forecast", "neural");
        response.Variants.Should().NotContainKey("new-checkout");
    }

    [Fact]
    public async Task HandleAsync_WithNoFeatureServices_StillReturnsModulesAndGrants() {
        var manifest = new ClientCapabilityManifest {
            Modules = [new ClientModuleManifest { Name = "Billing", Enabled = true }]
        };
        var user = new FakeCurrentUser { UserId = string.Empty, IsAuthenticated = false, Roles = [] };

        // No feature-flag/variant services and no authorization options registered.
        var handler = new SessionHandler(user, manifest);
        var result = await handler.HandleAsync(new SessionRequest(), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Modules.Should().ContainKey("Billing");
        result.Value!.Flags.Should().BeEmpty();
        result.Value!.Variants.Should().BeEmpty();
        result.Value!.User.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public async Task HandleAsync_WithAnonymousShippedCurrentUser_ProjectsEmptyIdWithoutThrowing() {
        var manifest = new ClientCapabilityManifest {
            Modules = [new ClientModuleManifest { Name = "Billing", Enabled = true }]
        };
        // The shipped ICurrentUser: unseeded, it is an anonymous caller whose UserId *throws* (the contract is
        // non-nullable and there is no id). Session bootstrap must consult IsAuthenticated first — reading UserId
        // unconditionally would surface "User id claim 'sub' is not set." for every anonymous session request.
        var user = new ClaimsPrincipalCurrentUser(new ClaimsCurrentUserOptions());

        var handler = new SessionHandler(user, manifest);
        var result = await handler.HandleAsync(new SessionRequest(), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value!.User.IsAuthenticated.Should().BeFalse();
        result.Value!.User.Id.Should().BeEmpty();
    }

    [Fact]
    public async Task HandleAsync_UsesConfiguredPermissionClaimType() {
        var manifest = ClientCapabilityManifest.Empty;
        var user = new FakeCurrentUser {
            UserId = "u-1",
            IsAuthenticated = true,
            Claims = { ["scope"] = ["orders.read"] }
        };
        var options = new AuthorizationOptions { PermissionClaimType = "scope" };

        var handler = new SessionHandler(user, manifest, options);
        var result = await handler.HandleAsync(new SessionRequest(), TestContext.Current.CancellationToken);

        result.Value!.User.Permissions.Should().ContainSingle().Which.Should().Be("orders.read");
    }

    [Fact]
    public async Task AddElarionSession_RegistersHandler_AndMapElarionSessionRoutesIt() {
        var services = new ServiceCollection();
        services.AddSingleton<ICurrentUser>(new FakeCurrentUser { UserId = "u-1", IsAuthenticated = true });
        services.AddElarionSession(new ClientCapabilityManifest {
            Modules = [new ClientModuleManifest { Name = "Billing", Enabled = true }]
        });
        using var provider = services.BuildServiceProvider();

        provider.GetService<IHandler<SessionRequest, Result<SessionResponse>>>()
            .Should().BeOfType<SessionHandler>();

        var dispatcher = new OperationDispatcher().MapElarionSession().Freeze();
        dispatcher.TryGetRoute("elarion.session", OperationTransports.Rpc, out _).Should().BeTrue();
        dispatcher.TryGetRoute("elarion.session", OperationTransports.Mcp, out _).Should().BeTrue();

        using var scope = provider.CreateScope();
        var result = await dispatcher.DispatchAsync(
            "elarion.session", new SessionRequest(), scope.ServiceProvider, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().BeOfType<SessionResponse>()
            .Which.Modules.Should().ContainKey("Billing");
    }

    [Fact]
    public void AddElarionSession_ContributesSessionJsonContextToCanonicalSerialization() {
        var services = new ServiceCollection();
        services.AddElarionSession(ClientCapabilityManifest.Empty);
        using var provider = services.BuildServiceProvider();

        var serialization = provider.GetRequiredService<IElarionJsonSerialization>();

        // AOT-strict: GetTypeInfo throws for a type absent from every source-gen context, so a non-null result
        // proves AddElarionSession self-registered SessionJsonContext — the host wires no serialization for it.
        serialization.GetTypeInfo<SessionResponse>().Should().NotBeNull();
        serialization.GetTypeInfo<SessionRequest>().Should().NotBeNull();
    }

    [Fact]
    public async Task HandleAsync_WithNoContributors_LeavesSectionsNull() {
        var handler = new SessionHandler(new FakeCurrentUser(), ClientCapabilityManifest.Empty);

        var result = await handler.HandleAsync(new SessionRequest(), TestContext.Current.CancellationToken);

        result.Value!.Sections.Should().BeNull();
    }

    // Spec 0088, FR-009: the session's way in admits every caller, as the way in of an [AllowAnonymous] operation does,
    // since it answers each caller its own snapshot: an anonymous caller is answered its anonymous snapshot, and a global
    // rule that refuses everyone is not asked. The operation that requires a permission is refused under the same rule,
    // so the rule is in force. The operations are the generated ones of WayInTestsModule.
    [Fact]
    public async Task Spec0088_FR009_TheSessionsWayIn_AdmitsEveryCaller_AsTheWayInOfAnAnonymousOperationDoes() {
        var ct = TestContext.Current.CancellationToken;
        var lockdown = new Lockdown();
        var services = new ServiceCollection();
        services.AddLogging()
            .AddSingleton(new WayInStages())
            .AddSingleton(lockdown)
            .AddElarionClaimsCurrentUser()
            .AddElarionAuthorization(static grants => grants.GrantAllToAuthenticated())
            .AddElarionGlobalAuthorizationRule<LockdownRule>()
            .AddElarionSession(ClientCapabilityManifest.Empty);
        WayInTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        await using var host = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        foreach (var caller in new[] { Anonymous(), SignedIn("ed") }) {
            var context = new DispatchScopeContext();
            context.Set(caller);
            await using var scope = host.CreateDispatchScope(context);
            var session = await scope.ServiceProvider
                .GetRequiredService<IOperation<SessionRequest, Result<SessionResponse>>>()
                .HandleAsync(new SessionRequest(), ct);
            var open = await scope.ServiceProvider.GetRequiredService<IOperation<Open.Query, Result<string>>>()
                .HandleAsync(new Open.Query(), ct);
            var guarded = await scope.ServiceProvider.GetRequiredService<IOperation<Guarded.Command, Result<string>>>()
                .HandleAsync(new Guarded.Command(), ct);

            session.Value!.User.IsAuthenticated.Should().Be(caller.Identity!.IsAuthenticated);
            open.Value.Should().Be("open ran");
            guarded.IsSuccess.Should().BeFalse("an operation that is not anonymous is refused under the lockdown");
        }

        lockdown.Asked.Should().Equal([nameof(Guarded)], "the rule is asked for the signed-in caller of Guarded only");
    }

    private static System.Security.Claims.ClaimsPrincipal Anonymous() {
        return new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity());
    }

    private static System.Security.Claims.ClaimsPrincipal SignedIn(string id) {
        return new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("sub", id)], "test"));
    }

    /// <summary>The handlers a global rule that refuses everyone was asked about.</summary>
    private sealed class Lockdown {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _asked = new();

        public IReadOnlyList<string> Asked => [.. _asked];

        public void Add(string handler) {
            _asked.Enqueue(handler);
        }
    }

    private sealed class LockdownRule(Lockdown lockdown) : IGlobalAuthorizationRule {
        public ValueTask<AppError?> EvaluateAsync(AuthorizationContext context, CancellationToken ct) {
            lockdown.Add(context.HandlerType?.Name ?? "?");
            return ValueTask.FromResult<AppError?>(AppError.Forbidden("Locked down."));
        }
    }

    [Fact]
    public async Task HandleAsync_OmitsSectionsWhoseContributorReturnedNull() {
        var handler = new SessionHandler(
            new FakeCurrentUser(), ClientCapabilityManifest.Empty, null, null, null,
            [
                Section("tenant", new TenantSection { Name = "Acme", Theme = "dark" }),
                Section("absent", null)
            ]);

        var result = await handler.HandleAsync(new SessionRequest(), TestContext.Current.CancellationToken);

        result.Value!.Sections.Should().ContainKey("tenant");
        result.Value!.Sections.Should().NotContainKey("absent");
    }

    [Fact]
    public async Task HandleAsync_WithOnlyNullContributors_LeavesSectionsNull() {
        var handler = new SessionHandler(
            new FakeCurrentUser(), ClientCapabilityManifest.Empty, null, null, null,
            [Section("absent", null)]);

        var result = await handler.HandleAsync(new SessionRequest(), TestContext.Current.CancellationToken);

        result.Value!.Sections.Should().BeNull();
    }

    [Fact]
    public void Spec0119_TwoContributorsOfOneSectionName_AreRefusedWhereTheyAreRegistered() {
        var services = new ServiceCollection();
        services.AddElarionClientSnapshotContributor<TenantSectionContributor, TenantSection>(TenantSectionJsonContext.Default);

        var act = () => services.AddElarionClientSnapshotContributor<OtherTenantContributor, OtherTenant>();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*'tenant'*TenantSectionContributor*OtherTenantContributor*");
    }

    [Fact]
    public void Spec0119_AContributorsSection_IsDeclaredWithItsNameAndPayloadType() {
        var services = new ServiceCollection();
        services.AddElarionClientSnapshotContributor<TenantSectionContributor, TenantSection>(TenantSectionJsonContext.Default);
        using var provider = services.BuildServiceProvider();

        provider.GetServices<ClientSnapshotSection>().Should().Equal(
            new ClientSnapshotSection("tenant", typeof(TenantSection), typeof(TenantSectionContributor)));
    }

    private static ClientSnapshotSectionReader Section(string name, object? payload) {
        return new ClientSnapshotSectionReader(name, _ => ValueTask.FromResult(payload));
    }

    [Fact]
    public async Task HandleAsync_PropagatesAContributorsException_RatherThanDegradingTheSnapshot() {
        // No swallow-and-continue: a contributor that fails is a bug in the host's bootstrap data, and hiding
        // it would ship the frontend a snapshot that is silently missing a section it was built to expect.
        var handler = new SessionHandler(
            new FakeCurrentUser(), ClientCapabilityManifest.Empty, null, null, null,
            [
                Section("tenant", new TenantSection { Name = "Acme", Theme = "dark" }),
                new ClientSnapshotSectionReader("broken", static _ => throw new InvalidOperationException("contributor exploded"))
            ]);

        var act = async () => await handler.HandleAsync(new SessionRequest(), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("contributor exploded");
    }

    [Fact]
    public void AddElarionClientSnapshotContributor_IsAdditive_AndContributesItsSectionResolver() {
        var services = new ServiceCollection();
        services.AddElarionSession(ClientCapabilityManifest.Empty);
        services.AddElarionClientSnapshotContributor<TenantSectionContributor, TenantSection>(TenantSectionJsonContext.Default);
        services.AddElarionClientSnapshotContributor<TenantSectionContributor, TenantSection>(TenantSectionJsonContext.Default);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetServices<ClientSnapshotSectionReader>().Should().ContainSingle();

        // AOT-strict: GetTypeInfo throws for a type absent from every source-gen context, so a non-null result
        // proves the registration contributed the section's own resolver to the canonical chain.
        var serialization = scope.ServiceProvider.GetRequiredService<IElarionJsonSerialization>();
        serialization.GetTypeInfo<TenantSection>().Should().NotBeNull();
    }

    [Fact]
    public async Task ContributedSectionsSerializeCamelCased_AndRoundTripThroughCanonicalSerialization() {
        var services = new ServiceCollection();
        services.AddSingleton<ICurrentUser>(new FakeCurrentUser { UserId = "u-1", IsAuthenticated = true });
        services.AddElarionSession(ClientCapabilityManifest.Empty);
        services.AddElarionClientSnapshotContributor<TenantSectionContributor, TenantSection>(TenantSectionJsonContext.Default);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var serialization = scope.ServiceProvider.GetRequiredService<IElarionJsonSerialization>();
        var handler = scope.ServiceProvider.GetRequiredService<IHandler<SessionRequest, Result<SessionResponse>>>();
        var response = (await handler.HandleAsync(new SessionRequest(), TestContext.Current.CancellationToken)).Value!;

        var json = JsonSerializer.Serialize(response, serialization.GetTypeInfo<SessionResponse>());

        using var document = JsonDocument.Parse(json);
        var tenant = document.RootElement.GetProperty("sections").GetProperty("tenant");
        tenant.GetProperty("name").GetString().Should().Be("Acme");
        // The section payload's own context owns its naming policy, and it round-trips as its declared type.
        tenant.GetProperty("theme").GetString().Should().Be("dark");
        JsonSerializer.Deserialize(tenant.GetRawText(), serialization.GetTypeInfo<TenantSection>())
            .Should().Be(new TenantSection { Name = "Acme", Theme = "dark" });
    }

    [Fact]
    public async Task SectionsIsAbsentFromTheWireWhenNoContributorIsRegistered() {
        var services = new ServiceCollection();
        services.AddSingleton<ICurrentUser>(new FakeCurrentUser());
        services.AddElarionSession(ClientCapabilityManifest.Empty);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var serialization = scope.ServiceProvider.GetRequiredService<IElarionJsonSerialization>();
        var handler = scope.ServiceProvider.GetRequiredService<IHandler<SessionRequest, Result<SessionResponse>>>();
        var response = (await handler.HandleAsync(new SessionRequest(), TestContext.Current.CancellationToken)).Value!;

        var json = JsonSerializer.Serialize(response, serialization.GetTypeInfo<SessionResponse>());

        // The pre-seam wire shape is unchanged for a host with no contributors.
        json.Should().NotContain("sections");
    }

    private sealed class FakeCurrentUser : ICurrentUser {
        public string UserId { get; init; } = string.Empty;
        public string? Email { get; init; }
        public IReadOnlyList<string> Roles { get; init; } = [];
        public bool IsAuthenticated { get; init; }
        public Dictionary<string, string[]> Claims { get; } = new();

        public bool IsInRole(string role) {
            return Roles.Contains(role);
        }

        public bool HasClaim(string type, string value) {
            return Claims.TryGetValue(type, out var values) && values.Contains(value);
        }

        public IEnumerable<string> GetClaimValues(string type) {
            return Claims.TryGetValue(type, out var values) ? values : [];
        }
    }
}

/// <summary>A contributed section payload with its own source-generated context — the documented shape.</summary>
internal sealed record TenantSection {
    public required string Name { get; init; }
    public required string Theme { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TenantSection))]
internal sealed partial class TenantSectionJsonContext : JsonSerializerContext;

internal sealed class TenantSectionContributor : IClientSnapshotContributor<TenantSection> {
    public static string SectionName => "tenant";

    public ValueTask<TenantSection?> GetSectionAsync(CancellationToken ct) {
        return ValueTask.FromResult<TenantSection?>(new TenantSection { Name = "Acme", Theme = "dark" });
    }
}

internal sealed record OtherTenant;

internal sealed class OtherTenantContributor : IClientSnapshotContributor<OtherTenant> {
    public static string SectionName => "tenant";

    public ValueTask<OtherTenant?> GetSectionAsync(CancellationToken ct) {
        return ValueTask.FromResult<OtherTenant?>(null);
    }
}
