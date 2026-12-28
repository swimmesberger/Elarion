using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions.MultiTenancy;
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
    public void SystemScope_IsOffByDefault_AndNestsByDepth() {
        var context = new TenantContext(new CountingResolver("tenant-a"));

        context.IsSystemScope.Should().BeFalse();
        using (context.SystemScope()) {
            using (context.SystemScope()) {
                context.IsSystemScope.Should().BeTrue();
            }

            // The inner dispose must not end the outer declaration.
            context.IsSystemScope.Should().BeTrue();
        }

        context.IsSystemScope.Should().BeFalse();
    }

    [Fact]
    public void SystemScope_DisposingTwice_DoesNotEndAnEnclosingScope() {
        var context = new TenantContext(new CountingResolver(null));

        var outer = context.SystemScope();
        var inner = context.SystemScope();
        inner.Dispose();
        inner.Dispose();

        context.IsSystemScope.Should().BeTrue();
        outer.Dispose();
        context.IsSystemScope.Should().BeFalse();
    }

    // ADR-0294: the innermost scope says what the work is for.
    [Fact]
    public void Scope_InsideASystemScope_IsWorkOfThatTenant_UntilItIsLeft() {
        var context = new TenantContext(new CountingResolver("resolved"));

        using (context.SystemScope()) {
            using (context.Scope("acme")) {
                context.IsSystemScope.Should().BeFalse();
                context.TenantId.Should().Be("acme");
                using (context.SystemScope()) {
                    context.IsSystemScope.Should().BeTrue();
                    using (context.Scope("globex")) {
                        context.IsSystemScope.Should().BeFalse();
                        context.TenantId.Should().Be("globex");
                    }

                    context.IsSystemScope.Should().BeTrue();
                }

                context.IsSystemScope.Should().BeFalse();
                context.TenantId.Should().Be("acme");
            }

            context.IsSystemScope.Should().BeTrue();
        }

        context.IsSystemScope.Should().BeFalse();
        context.TenantId.Should().Be("resolved");
    }

    [Fact]
    public void SystemScope_InsideATenant_StillSpansEveryTenant() {
        var context = new TenantContext(new CountingResolver(null));

        using (context.Scope("acme")) {
            using (context.SystemScope()) context.IsSystemScope.Should().BeTrue();
            context.IsSystemScope.Should().BeFalse();
            context.TenantId.Should().Be("acme");
        }
    }

    // A handle ends its own scope only, whatever the order they are disposed in: none widens the work to every tenant.
    [Fact]
    public void DisposingTheEnclosingSystemScopeFirst_LeavesTheTenantInForce_AndNoSystemScopeBehind() {
        var context = new TenantContext(new CountingResolver("resolved"));
        var system = context.SystemScope();
        var tenant = context.Scope("acme");

        system.Dispose();
        context.IsSystemScope.Should().BeFalse();
        context.TenantId.Should().Be("acme");

        tenant.Dispose();
        context.IsSystemScope.Should().BeFalse();
        context.TenantId.Should().Be("resolved");
    }

    [Fact]
    public void DisposingTheEnclosingTenantFirst_LeavesTheInnerScopeInForce_AndNoTenantBehind() {
        var context = new TenantContext(new CountingResolver("resolved"));
        var acme = context.Scope("acme");
        var system = context.SystemScope();

        acme.Dispose();
        context.IsSystemScope.Should().BeTrue();
        context.TenantId.Should().Be("resolved");
        system.Dispose();
        context.IsSystemScope.Should().BeFalse();

        var outer = context.Scope("acme");
        var inner = context.Scope("globex");
        outer.Dispose();
        context.TenantId.Should().Be("globex");
        inner.Dispose();
        context.TenantId.Should().Be("resolved");
    }

    [Fact]
    public void DisposingATenantTwice_DoesNotEndTheSystemScopeAroundIt() {
        var context = new TenantContext(new CountingResolver(null));

        using (context.SystemScope()) {
            var tenant = context.Scope("acme");
            tenant.Dispose();
            using (context.Scope("globex")) {
                tenant.Dispose();
                context.TenantId.Should().Be("globex");
                context.IsSystemScope.Should().BeFalse();
            }

            context.IsSystemScope.Should().BeTrue();
        }
    }

    [Fact]
    public void ClaimsResolver_ReadsTheConfiguredClaim() {
        var user = new FakeCurrentUser {
            IsAuthenticated = true, Claims = [("workspace", "ws-7")]
        };

        new ClaimsTenantResolver(user, new TenantScopingOptions { ClaimType = "workspace" })
            .Resolve().Should().Be("ws-7");
    }

    [Fact]
    public void ClaimsResolver_DefaultsToTheTenantClaim() {
        var user = new FakeCurrentUser { IsAuthenticated = true, Claims = [("tenant", "t-1")] };

        new ClaimsTenantResolver(user, new TenantScopingOptions()).Resolve().Should().Be("t-1");
    }

    [Fact]
    public void ClaimsResolver_UnauthenticatedPrincipalHasNoTenant() {
        var user = new FakeCurrentUser { IsAuthenticated = false, Claims = [("tenant", "t-1")] };

        new ClaimsTenantResolver(user, new TenantScopingOptions()).Resolve().Should().BeNull();
    }

    [Fact]
    public void ClaimsResolver_AmbiguousTenantClaimsDenyRatherThanPickOne() {
        var user = new FakeCurrentUser {
            IsAuthenticated = true, Claims = [("tenant", "t-1"), ("tenant", "t-2")]
        };

        new ClaimsTenantResolver(user, new TenantScopingOptions()).Resolve().Should().BeNull();
    }

    [Fact]
    public void ClaimsResolver_IgnoresABlankClaimValue() {
        var user = new FakeCurrentUser { IsAuthenticated = true, Claims = [("tenant", "   ")] };

        new ClaimsTenantResolver(user, new TenantScopingOptions()).Resolve().Should().BeNull();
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
