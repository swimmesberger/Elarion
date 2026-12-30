using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;
using Elarion.MultiTenancy;
using Elarion.Tests.Authorization;
using Xunit;

namespace Elarion.Tests.MultiTenancy;

public sealed class TenantContextTests {
    [Fact]
    public void TenantId_ResolvesOnceAndCachesForTheScope() {
        var resolver = new CountingResolver("tenant-a");
        var context = new TenantContext(resolver);

        _ = context.TenantId;
        _ = context.TenantId;

        context.TenantId.Should().Be("tenant-a");
        resolver.Calls.Should().Be(1);
    }

    // A read before the principal is seeded (middleware ahead of UseElarion in the request scope) must not leave the
    // rest of the request without a tenant.
    [Fact]
    public void TenantId_DoesNotCacheAnAbsentTenant() {
        var resolver = new CountingResolver(null);
        var context = new TenantContext(resolver);

        context.TenantId.Should().BeNull();
        resolver.TenantId = "tenant-a";

        context.TenantId.Should().Be("tenant-a");
        resolver.Calls.Should().Be(2);
    }

    [Fact]
    public void TenantId_OnceFound_StaysForTheScope_WhenTheSamePrincipalIsSeededAgain() {
        var resolver = new CountingResolver("tenant-a");
        var context = new TenantContext(resolver);
        var principal = new ClaimsPrincipal();
        context.PrincipalSeeded(principal);

        _ = context.TenantId;
        resolver.TenantId = "tenant-b";
        context.PrincipalSeeded(principal);

        context.TenantId.Should().Be("tenant-a");
        resolver.Calls.Should().Be(1);
    }

    [Fact]
    public void TenantId_IsResolvedAgain_ForADifferentPrincipal() {
        var resolver = new CountingResolver("tenant-a");
        var context = new TenantContext(resolver);
        context.PrincipalSeeded(new ClaimsPrincipal());
        _ = context.TenantId;

        resolver.TenantId = "tenant-b";
        context.PrincipalSeeded(new ClaimsPrincipal());

        context.TenantId.Should().Be("tenant-b");
    }

    [Fact]
    public void ADifferentPrincipal_LeavesAnExplicitScopeAlone() {
        var context = new TenantContext(new CountingResolver("resolved"));

        using (context.Scope("explicit")) {
            context.PrincipalSeeded(new ClaimsPrincipal());
            context.TenantId.Should().Be("explicit");
        }
    }

    [Fact]
    public void Scope_OverridesTheResolverAndRestoresOnDispose() {
        var context = new TenantContext(new CountingResolver("resolved"));

        using (context.Scope("explicit")) {
            context.TenantId.Should().Be("explicit");
        }

        context.TenantId.Should().Be("resolved");
    }

    [Fact]
    public void Scope_Nests_AndRestoresTheEnclosingTenant() {
        var context = new TenantContext(new CountingResolver(null));

        using (context.Scope("outer")) {
            using (context.Scope("inner")) {
                context.TenantId.Should().Be("inner");
            }

            context.TenantId.Should().Be("outer");
        }

        context.TenantId.Should().BeNull();
    }

    [Fact]
    public void Scope_RejectsABlankTenant() {
        var context = new TenantContext(new CountingResolver(null));

        var act = () => context.Scope("  ");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void OwnStore_IsOffByDefault_AndNestsByDepth() {
        var context = new TenantContext(new CountingResolver("tenant-a"));

        context.IsOwnStore.Should().BeFalse();
        using (context.OwnStore()) {
            using (context.OwnStore()) {
                context.IsOwnStore.Should().BeTrue();
            }

            // The inner dispose must not end the outer declaration.
            context.IsOwnStore.Should().BeTrue();
        }

        context.IsOwnStore.Should().BeFalse();
    }

    [Fact]
    public void OwnStore_DisposingTwice_DoesNotEndAnEnclosingScope() {
        var context = new TenantContext(new CountingResolver(null));

        var outer = context.OwnStore();
        var inner = context.OwnStore();
        inner.Dispose();
        inner.Dispose();

        context.IsOwnStore.Should().BeTrue();
        outer.Dispose();
        context.IsOwnStore.Should().BeFalse();
    }

    // ADR-0294: the innermost scope says what the work is for.
    [Fact]
    public void Scope_InsideTheOwnStore_IsWorkOfThatTenant_UntilItIsLeft() {
        var context = new TenantContext(new CountingResolver("resolved"));

        using (context.OwnStore()) {
            using (context.Scope("acme")) {
                context.IsOwnStore.Should().BeFalse();
                context.TenantId.Should().Be("acme");
                using (context.OwnStore()) {
                    context.IsOwnStore.Should().BeTrue();
                    using (context.Scope("globex")) {
                        context.IsOwnStore.Should().BeFalse();
                        context.TenantId.Should().Be("globex");
                    }

                    context.IsOwnStore.Should().BeTrue();
                }

                context.IsOwnStore.Should().BeFalse();
                context.TenantId.Should().Be("acme");
            }

            context.IsOwnStore.Should().BeTrue();
        }

        context.IsOwnStore.Should().BeFalse();
        context.TenantId.Should().Be("resolved");
    }

    [Fact]
    public void OwnStore_InsideATenant_IsWorkOfNoTenant() {
        var context = new TenantContext(new CountingResolver(null));

        using (context.Scope("acme")) {
            using (context.OwnStore()) context.IsOwnStore.Should().BeTrue();
            context.IsOwnStore.Should().BeFalse();
            context.TenantId.Should().Be("acme");
        }
    }

    // A handle ends its own scope only, whatever the order they are disposed in: none takes the work out of its tenant.
    [Fact]
    public void DisposingTheEnclosingOwnStoreFirst_LeavesTheTenantInForce_AndNoOwnStoreBehind() {
        var context = new TenantContext(new CountingResolver("resolved"));
        var own = context.OwnStore();
        var tenant = context.Scope("acme");

        own.Dispose();
        context.IsOwnStore.Should().BeFalse();
        context.TenantId.Should().Be("acme");

        tenant.Dispose();
        context.IsOwnStore.Should().BeFalse();
        context.TenantId.Should().Be("resolved");
    }

    [Fact]
    public void DisposingTheEnclosingTenantFirst_LeavesTheInnerScopeInForce_AndNoTenantBehind() {
        var context = new TenantContext(new CountingResolver("resolved"));
        var acme = context.Scope("acme");
        var own = context.OwnStore();

        acme.Dispose();
        context.IsOwnStore.Should().BeTrue();
        context.TenantId.Should().Be("resolved");
        own.Dispose();
        context.IsOwnStore.Should().BeFalse();

        var outer = context.Scope("acme");
        var inner = context.Scope("globex");
        outer.Dispose();
        context.TenantId.Should().Be("globex");
        inner.Dispose();
        context.TenantId.Should().Be("resolved");
    }

    [Fact]
    public void DisposingATenantTwice_DoesNotEndTheOwnStoreAroundIt() {
        var context = new TenantContext(new CountingResolver(null));

        using (context.OwnStore()) {
            var tenant = context.Scope("acme");
            tenant.Dispose();
            using (context.Scope("globex")) {
                tenant.Dispose();
                context.TenantId.Should().Be("globex");
                context.IsOwnStore.Should().BeFalse();
            }

            context.IsOwnStore.Should().BeTrue();
        }
    }

    [Fact]
    public void ClaimsResolver_ReadsTheConfiguredClaim() {
        var user = new FakeCurrentUser {
            IsAuthenticated = true, Claims = [("workspace", "ws-7")]
        };

        new ClaimsTenantResolver(user, new StoreClaim("workspace"))
            .Resolve().Should().Be("ws-7");
    }

    [Fact]
    public void ClaimsResolver_ReadsTheTenantClaim() {
        var user = new FakeCurrentUser { IsAuthenticated = true, Claims = [("tenant", "t-1")] };

        new ClaimsTenantResolver(user, new StoreClaim("tenant")).Resolve().Should().Be("t-1");
    }

    [Fact]
    public void ClaimsResolver_UnauthenticatedPrincipalHasNoTenant() {
        var user = new FakeCurrentUser { IsAuthenticated = false, Claims = [("tenant", "t-1")] };

        new ClaimsTenantResolver(user, new StoreClaim("tenant")).Resolve().Should().BeNull();
    }

    [Fact]
    public void ClaimsResolver_AmbiguousTenantClaimsDenyRatherThanPickOne() {
        var user = new FakeCurrentUser {
            IsAuthenticated = true, Claims = [("tenant", "t-1"), ("tenant", "t-2")]
        };

        new ClaimsTenantResolver(user, new StoreClaim("tenant")).Resolve().Should().BeNull();
    }

    [Fact]
    public void ClaimsResolver_IgnoresABlankClaimValue() {
        var user = new FakeCurrentUser { IsAuthenticated = true, Claims = [("tenant", "   ")] };

        new ClaimsTenantResolver(user, new StoreClaim("tenant")).Resolve().Should().BeNull();
    }

    private sealed class CountingResolver(string? tenantId) : ITenantResolver {
        public int Calls { get; private set; }

        public string? TenantId { get; set; } = tenantId;

        public string? Resolve() {
            Calls++;
            return TenantId;
        }
    }
}
