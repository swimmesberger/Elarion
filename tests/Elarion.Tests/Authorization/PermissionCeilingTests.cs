using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Modules;
using Elarion.Authorization;
using Elarion.Pipeline;
using Elarion.Session;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// The permission ceiling (spec 0081, FR-009 to FR-011): a caller with <c>elarion:permission-ceiling</c> claims holds a
/// permission only when its user holds it and the ceiling names it or a set that contains it, in every place that
/// decides a permission, and passes only operations that require a permission.
/// </summary>
public sealed class PermissionCeilingTests {
    private const string KeepTheBooks = "ledger:keep";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Spec0081_FR009_ACeilingCaller_HoldsWhatItsUserHolds_AndTheCeilingNames() {
        using var services = Services(grants => grants.Grant("staff", KeepTheBooks, "ledger.audit"));
        var grants = services.GetRequiredService<IPermissionGrants>();

        var direct = User(["staff"], ["ledger.read"]);
        grants.Holds(direct, "ledger.read").Should().BeTrue("the ceiling names it and the user holds it");
        grants.Holds(direct, "ledger.book").Should().BeFalse("the user holds it, the ceiling does not name it");
        grants.Holds(direct, "ledger.audit").Should().BeFalse("the user holds it, the ceiling does not name it");

        var throughSet = User(["staff"], [KeepTheBooks]);
        grants.Holds(throughSet, "ledger.read").Should().BeTrue("the set in the ceiling contains it");
        grants.Holds(throughSet, "ledger.book").Should().BeTrue("the set in the ceiling contains it");
        grants.Holds(throughSet, "ledger.audit").Should().BeFalse("the set does not contain it");
    }

    [Fact]
    public void Spec0081_FR009_ACeilingNeverGrants_WhatTheUserLacks() {
        using var services = Services(grants => grants.Grant("staff", "ledger.read"));
        var grants = services.GetRequiredService<IPermissionGrants>();

        var outsider = User([], ["ledger.read", KeepTheBooks]);

        grants.Holds(outsider, "ledger.read").Should().BeFalse();
        grants.Holds(outsider, "ledger.book").Should().BeFalse();
    }

    [Fact]
    public void Spec0081_FR009_WithoutACeiling_NothingChanges() {
        using var services = Services(grants => grants.Grant("staff", KeepTheBooks, "ledger.audit"));
        var grants = services.GetRequiredService<IPermissionGrants>();

        var staff = User(["staff"]);

        PermissionCeiling.Applies(staff).Should().BeFalse();
        grants.Holds(staff, "ledger.read").Should().BeTrue();
        grants.Holds(staff, "ledger.audit").Should().BeTrue();
    }

    [Fact]
    public void Spec0081_FR009_WithoutGrants_ASetInTheCeiling_AdmitsNothing() {
        var claimed = new FakeCurrentUser {
            IsAuthenticated = true,
            Claims = [("permission", "ledger.read"), (PermissionCeiling.ClaimType, KeepTheBooks)]
        };

        PermissionCeiling.Admits(claimed, null, "ledger.read").Should().BeFalse();
        ((ICurrentUser)new DefaultCurrentUser(claimed)).HoldsPermission("ledger.read").Should()
            .BeFalse("the default current user cannot expand a set, so it holds less, never more");
    }

    [Fact]
    public void Spec0081_FR010_TheRegisteredChecker_CutsAHostCheckerThatGrantsMore() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(LedgerModule());
        services.AddSingleton<ICurrentUser>(User(["admin"], ["ledger.read"]));
        services.AddScoped<IPermissionChecker, AdminHoldsEverything>();
        services.AddElarionAuthorization();
        services.AddElarionAuthorization();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var checker = scope.ServiceProvider.GetRequiredService<IPermissionChecker>();

        checker.Holds("ledger.read").Should().BeTrue();
        checker.Holds("ledger.book").Should().BeFalse("the host's checker grants it, the ceiling does not name it");
        scope.ServiceProvider.GetRequiredService<ClaimsPermissionChecker>().Should().NotBeNull(
            "a host checker still takes the default as its inner check");
    }

    [Fact]
    public async Task Spec0081_FR010_TheGate_CutsAnyChecker_ItIsGiven() {
        var caller = User(["admin"], ["ledger.read"]);
        var options = new AuthorizationOptions();
        var authorizer = new ClaimsAuthorizer(caller, [], new StubResourceAuthorizer(), options,
            NullLogger<ClaimsAuthorizer>.Instance, permissions: new AdminHoldsEverything(caller));

        (await authorizer.AuthorizeAsync(Requirements(permissions: ["ledger.read"]), null, Ct)).Should().BeNull();
        (await authorizer.AuthorizeAsync(Requirements(permissions: ["ledger.book"]), null, Ct))!.Kind
            .Should().Be(ErrorKind.Forbidden);
        (await authorizer.AuthorizeGateAsync(Requirements(permissions: ["ledger.book"]), Ct))!.Kind
            .Should().Be(ErrorKind.Forbidden);
    }

    [Fact]
    public async Task Spec0134_FR004_ACeilingCutsTheAlternativesOfAPermission() {
        var caller = User(["admin"], ["ledger.read"]);
        var authorizer = new ClaimsAuthorizer(caller, [], new StubResourceAuthorizer(), new AuthorizationOptions(),
            NullLogger<ClaimsAuthorizer>.Instance, permissions: new AdminHoldsEverything(caller));

        AuthorizationRequirements Either(string alternative) => Requirements() with {
            Permissions = [new PermissionRequirement("ledger.book") { AnyOf = [alternative] }]
        };

        (await authorizer.AuthorizeAsync(Either("ledger.read"), null, Ct)).Should().BeNull();
        (await authorizer.AuthorizeAsync(Either("ledger.audit"), null, Ct))!.Kind.Should().Be(ErrorKind.Forbidden);
    }

    [Fact]
    public async Task Spec0081_FR010_TheSessionSnapshot_ListsOnlyWhatTheCeilingAdmits() {
        using var services = Services(grants => grants.Grant("staff", KeepTheBooks, "ledger.audit"));
        var caller = new FakeCurrentUser {
            IsAuthenticated = true,
            Roles = ["staff"],
            Claims = [("permission", "ledger.export"), (PermissionCeiling.ClaimType, "ledger.read")]
        };
        var checker = new CeilingPermissionChecker(
            new ClaimsPermissionChecker(caller, services.GetRequiredService<IPermissionGrants>()),
            caller, services.GetRequiredService<IPermissionGrants>());
        var session = new SessionHandler(caller, ClientCapabilityManifest.Empty, permissionChecker: checker,
            permissionCatalog: services.GetRequiredService<IPermissionCatalog>());

        var result = await session.HandleAsync(new SessionRequest(), Ct);

        result.Value.User.Permissions.Should().Equal("ledger.read");
    }

    [Theory]
    [InlineData("authenticated")]
    [InlineData("role")]
    [InlineData("claim")]
    [InlineData("policy")]
    [InlineData("resource")]
    public async Task Spec0081_FR011_AnOperationNoPermissionGuards_RefusesACeilingCaller(string guard) {
        var caller = User(["admin"], ["ledger.read"], claims: [("tier", "gold")]);
        var authorizer = Authorizer(caller);
        var requirements = guard switch {
            "authenticated" => Requirements(authenticated: true),
            "role" => Requirements(roles: ["admin"]),
            "claim" => Requirements(claims: [new RequireClaimAttribute("tier")]),
            "policy" => Requirements(policies: ["always"]),
            _ => Requirements(resources: [new ResourceRequirement(typeof(object), "Ledger", ResourceOperation.Read, 7)])
        };

        var refused = await authorizer.AuthorizeAsync(requirements, null, Ct);
        var withoutCeiling = await Authorizer(User(["admin"], claims: [("tier", "gold")]))
            .AuthorizeAsync(requirements, null, Ct);

        refused!.Kind.Should().Be(ErrorKind.Forbidden);
        withoutCeiling.Should().BeNull("the same caller without a ceiling passes");
    }

    [Fact]
    public async Task Spec0081_FR011_AnOperationThatRequiresAPermission_AlsoChecksItsRoles() {
        var caller = User(["staff"], ["ledger.read"]);
        var authorizer = Authorizer(caller, grants: new AuthorizationOptions().Grant("staff", "ledger.read"));

        (await authorizer.AuthorizeAsync(Requirements(permissions: ["ledger.read"]), null, Ct)).Should().BeNull();
        (await authorizer.AuthorizeAsync(Requirements(permissions: ["ledger.read"], roles: ["clerk"]), null, Ct))!
            .Kind.Should().Be(ErrorKind.Forbidden, "a role can narrow a token further, never widen it");
    }

    [Fact]
    public async Task Spec0081_FR011_AnAnonymousOperation_AndACallTheApplicationMakes_AdmitACeilingCaller() {
        var authorizer = Authorizer(User(["admin"], ["ledger.read"]));

        (await authorizer.AuthorizeAsync(Requirements(anonymous: true), null, Ct)).Should().BeNull();
        // A call the application makes in process passes its resource rules alone, marked as such (ADR-0245).
        var inProcess = Requirements(resources: [new ResourceRequirement(typeof(object), "Ledger", ResourceOperation.Read, 7)])
            with { InProcess = true };
        (await authorizer.AuthorizeAsync(inProcess, null, Ct)).Should()
            .BeNull("the application decided to make the nested call");
        (await authorizer.AuthorizeAsync(Requirements(roles: ["admin"]), null, Ct))!.Kind.Should()
            .Be(ErrorKind.Forbidden, "requirements without the mark are a caller's, wherever they are evaluated");
    }

    private static FakeCurrentUser User(IReadOnlyList<string> roles, IReadOnlyList<string>? ceiling = null,
        IReadOnlyList<(string, string)>? claims = null) {
        return new FakeCurrentUser {
            IsAuthenticated = true,
            Roles = roles,
            Claims = [.. claims ?? [], .. (ceiling ?? []).Select(static name => (PermissionCeiling.ClaimType, name))]
        };
    }

    private static ClaimsAuthorizer Authorizer(ICurrentUser user, AuthorizationOptions? grants = null) {
        var options = grants ?? new AuthorizationOptions().GrantAll("admin");
        return new ClaimsAuthorizer(user,
            [new NamedAuthorizationPolicy("always", new DelegateAuthorizationPolicy(static (_, _) => ValueTask.FromResult(true)))],
            new StubResourceAuthorizer(), options, NullLogger<ClaimsAuthorizer>.Instance);
    }

    private static AuthorizationRequirements Requirements(
        bool anonymous = false, bool authenticated = false, IReadOnlyList<string>? permissions = null,
        IReadOnlyList<string>? roles = null, IReadOnlyList<RequireClaimAttribute>? claims = null,
        IReadOnlyList<string>? policies = null, IReadOnlyList<ResourceRequirement>? resources = null) {
        return new AuthorizationRequirements(anonymous, authenticated,
            [.. (permissions ?? []).Select(static permission => new PermissionRequirement(permission))], roles ?? [], claims ?? [],
            policies ?? [], resources ?? []);
    }

    private static ServiceProvider Services(Action<AuthorizationOptions> configure) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(LedgerModule());
        services.AddElarionAuthorization(configure);
        return services.BuildServiceProvider();
    }

    private static PermissionCatalogModule LedgerModule() {
        return new PermissionCatalogModule {
            Module = "Ledger",
            Permissions = [Entry("ledger.read"), Entry("ledger.book"), Entry("ledger.audit")],
            Roles = [],
            PermissionSets = [
                new PermissionSetEntry {
                    Id = KeepTheBooks, Module = "Ledger", Name = "keep", Label = "Keep the books",
                    Permissions = ["ledger.read", "ledger.book"]
                }
            ]
        };
    }

    private static PermissionCatalogEntry Entry(string permission) {
        var dot = permission.LastIndexOf('.');
        return new PermissionCatalogEntry {
            Permission = permission, Resource = permission[..dot], Verb = permission[(dot + 1)..]
        };
    }

    // ICurrentUser's own default HoldsPermission, which reads no grants.
    private sealed class DefaultCurrentUser(FakeCurrentUser inner) : ICurrentUser {
        public string UserId => inner.UserId;
        public string? Email => inner.Email;
        public IReadOnlyList<string> Roles => inner.Roles;
        public bool IsAuthenticated => inner.IsAuthenticated;

        public bool IsInRole(string role) {
            return inner.IsInRole(role);
        }

        public bool HasClaim(string type, string value) {
            return inner.HasClaim(type, value);
        }

        public IEnumerable<string> GetClaimValues(string type) {
            return inner.GetClaimValues(type);
        }
    }

    // A host's checker that grants an administrator everything, as on the authorization page.
    private sealed class AdminHoldsEverything(ICurrentUser user) : IPermissionChecker {
        public bool Holds(string permission) {
            return user.IsInRole("admin");
        }
    }
}
