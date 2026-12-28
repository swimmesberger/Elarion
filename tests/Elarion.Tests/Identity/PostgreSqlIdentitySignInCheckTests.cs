using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions.Identity;
using Elarion.AspNetCore.Identity;
using Elarion.Tests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Xunit;

namespace Elarion.Tests.Identity;

/// <summary>
/// The sign-in check of ASP.NET Core Identity on the stores of the SQL session (spec 0141, FR-014), which <c>AddElarionIdentity</c>
/// registers without EF Core. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlIdentitySignInCheckTests(PostgreSqlIdentityFixture fixture) : IClassFixture<PostgreSqlIdentityFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("nothing", false)]
    [InlineData("locked out", true)]
    [InlineData("deleted", true)]
    [InlineData("lost the role", true)]
    [InlineData("changed the password", true)]
    public async Task Spec0141_FR014_OnTheSqlSession_APersonWhoSignsInNoMore_IsNamed(string change, bool ended) {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        var password = PostgreSqlIdentityFixture.NewPassword();
        ClaimsPrincipal page;
        string id, role;
        await using (var scope = host.CreateScope()) {
            var user = await scope.SignUpAsync(password);
            (id, role) = (user.Id.ToString(), (await scope.NewRoleAsync()).Name!);
            (await scope.Users().AddToRoleAsync(user, role)).ThrowOnFailure();
            page = await scope.SignIn<SqlUser>().CreateUserPrincipalAsync(user);
        }

        page.IsInRole(role).Should().BeTrue();

        await using (var scope = host.CreateScope()) {
            var users = scope.Users();
            var user = (await users.FindByIdAsync(id))!;
            var changing = change switch {
                "locked out" => users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddYears(1)),
                "deleted" => users.DeleteAsync(user),
                "lost the role" => users.RemoveFromRoleAsync(user, role),
                "changed the password" => users.ChangePasswordAsync(user, password, PostgreSqlIdentityFixture.NewPassword()),
                _ => Task.FromResult(IdentityResult.Success)
            };
            (await changing).ThrowOnFailure();
        }

        await using var asking = host.CreateScope();
        ISignInCheck check = asking.Get<IdentitySignInCheck<SqlUser>>();
        (await check.FindEndedAsync([page], Ct)).Should().HaveCount(ended ? 1 : 0);
    }
}
