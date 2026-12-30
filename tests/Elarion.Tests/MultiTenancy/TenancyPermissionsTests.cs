using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Tests.Authorization;
using Xunit;

namespace Elarion.Tests.MultiTenancy;

/// <summary>ADR-0327: who works for the whole application, and who does not although they hold everything.</summary>
public sealed class TenancyPermissionsTests {
    private const string TenantClaim = "tenant";

    [Fact]
    public void ARoleThatIsGrantedIt_WorksForTheWholeApplication() {
        Assert.True(Holds(Operators(), new FakeCurrentUser { IsAuthenticated = true, Roles = ["operator"] }));
    }

    [Fact]
    public void APermissionClaim_WorksForTheWholeApplication() {
        Assert.True(Holds(new AuthorizationOptions(), new FakeCurrentUser {
            IsAuthenticated = true, Claims = [(AuthorizationOptions.DefaultPermissionClaimType, TenancyPermissions.WholeApplication)]
        }));
    }

    [Fact]
    public void WhoHoldsEveryPermission_DoesNot() {
        var options = new AuthorizationOptions().GrantAllToAuthenticated().GrantAll("admin");
        var admin = new FakeCurrentUser { IsAuthenticated = true, Roles = ["admin"] };

        Assert.True(((IPermissionGrants)options).Holds(admin, "jobs.list"));
        Assert.False(Holds(options, admin));
    }

    [Fact]
    public void ACallerWhosePrincipalNamesATenant_DoesNot_WhateverTheirRoles() {
        Assert.False(Holds(Operators(), new FakeCurrentUser {
            IsAuthenticated = true, Roles = ["operator"], Claims = [(TenantClaim, "acme")]
        }));
    }

    [Fact]
    public void ACallerWhoIsNotSignedIn_DoesNot() {
        Assert.False(Holds(Operators(), new FakeCurrentUser { Roles = ["operator"] }));
    }

    private static AuthorizationOptions Operators() {
        return new AuthorizationOptions().Grant("operator", TenancyPermissions.WholeApplication);
    }

    private static bool Holds(AuthorizationOptions options, ICurrentUser user) {
        return TenancyPermissions.WorksForWholeApplication(user, TenantClaim, options, options);
    }
}
