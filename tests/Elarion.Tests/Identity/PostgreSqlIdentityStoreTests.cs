using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Identity;

/// <summary>
/// ASP.NET Core Identity on the SQL session against real PostgreSQL, driven through the managers an application calls
/// (spec 0139). Every read that proves a write runs in a scope of its own. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlIdentityStoreTests(PostgreSqlIdentityFixture fixture)
    : IClassFixture<PostgreSqlIdentityFixture>, IAsyncDisposable {
    private readonly List<StoreTestScope> _scopes = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A scope holds its connection, and the tests of the class share one host: each test closes the scopes it opened.
    public async ValueTask DisposeAsync() {
        foreach (var scope in _scopes) await scope.DisposeAsync();
    }

    private StoreTestScope Open(StoreTestHost host) {
        var scope = host.CreateScope();
        _scopes.Add(scope);
        return scope;
    }

    private async Task<StoreTestHost> HostAsync() {
        return await fixture.GetHostAsync(StoreHost.Sql);
    }

    [Fact]
    public async Task Spec0139_FR001_ASignedUpUser_IsFoundByIdNameAndEmail_AndDeletedWithEverythingOfIt() {
        var host = await HostAsync();
        var user = await Open(host).SignUpAsync(PostgreSqlIdentityFixture.NewPassword());

        var users = Open(host).Users();
        user.Id.Version.Should().Be(7);
        (await users.FindByIdAsync(user.Id.ToString()))!.Email.Should().Be(user.Email);
        (await users.FindByNameAsync(user.UserName!.ToUpperInvariant()))!.Id.Should().Be(user.Id);
        var found = await users.FindByEmailAsync(user.Email!);
        found!.Id.Should().Be(user.Id);
        (await users.FindByIdAsync("not-a-guid")).Should().BeNull();

        (await users.AddClaimAsync(found, new Claim("team", "blue"))).Succeeded.Should().BeTrue();
        (await users.DeleteAsync(found)).Succeeded.Should().BeTrue();

        (await Open(host).Users().FindByIdAsync(user.Id.ToString())).Should().BeNull();
        (await host.ScalarAsync<long>("SELECT count(*) FROM user_claims WHERE user_id = $1", user.Id)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0139_FR001_APasswordSignsIn_AndIssuesTheApplicationCookie() {
        var host = await HostAsync();
        var password = PostgreSqlIdentityFixture.NewPassword();
        var user = await Open(host).SignUpAsync(password);
        var request = new DefaultHttpContext();

        var signIn = Open(host).SignIn<SqlUser>(request);
        var wrong = await signIn.PasswordSignInAsync(user.UserName!, password + "x", isPersistent: false, lockoutOnFailure: false);
        var right = await signIn.PasswordSignInAsync(user.UserName!, password, isPersistent: false, lockoutOnFailure: false);

        wrong.Succeeded.Should().BeFalse();
        right.Succeeded.Should().BeTrue();
        request.Response.Headers.SetCookie.ToString().Should().Contain(IdentityConstants.ApplicationScheme);
    }

    [Fact]
    public async Task Spec0139_FR001_FailedSignIns_LockTheAccountOut_UntilItIsUnlocked() {
        var host = await HostAsync();
        var password = PostgreSqlIdentityFixture.NewPassword();
        var user = await Open(host).SignUpAsync(password);

        async Task<SignInResult> SignInAsync(string attempt) {
            return await Open(host).SignIn<SqlUser>().PasswordSignInAsync(user.UserName!, attempt, false, lockoutOnFailure: true);
        }

        (await SignInAsync("wrong")).IsLockedOut.Should().BeFalse();
        (await SignInAsync("wrong")).IsLockedOut.Should().BeTrue();
        (await SignInAsync(password)).IsLockedOut.Should().BeTrue();

        var users = Open(host).Users();
        var locked = (await users.FindByIdAsync(user.Id.ToString()))!;
        locked.LockoutEnd.Should().BeAfter(DateTimeOffset.UtcNow);
        (await users.SetLockoutEndDateAsync(locked, null)).Succeeded.Should().BeTrue();
        (await SignInAsync("wrong")).IsLockedOut.Should().BeFalse();
        (await SignInAsync(password)).Succeeded.Should().BeTrue();
        (await host.ScalarAsync<int>("SELECT access_failed_count FROM users WHERE id = $1", user.Id)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0139_FR001_ALockoutEndOfAnotherOffset_IsTheSameInstantWhenItIsRead() {
        var host = await HostAsync();
        var scope = Open(host);
        var user = await scope.SignUpAsync();
        var end = new DateTimeOffset(2099, 7, 1, 12, 0, 0, TimeSpan.FromHours(2));
        (await scope.Users().SetLockoutEndDateAsync(user, end)).Succeeded.Should().BeTrue();

        (await Open(host).Users().FindByIdAsync(user.Id.ToString()))!.LockoutEnd!.Value.UtcDateTime.Should().Be(end.UtcDateTime);
    }

    [Fact]
    public async Task Spec0139_FR001_Roles_AreGivenAndTaken() {
        var host = await HostAsync();
        var scope = Open(host);
        var editors = await scope.NewRoleAsync();
        var readers = await scope.NewRoleAsync();
        var user = await scope.SignUpAsync();
        (await scope.Users().AddToRolesAsync(user, [editors.Name!, readers.Name!])).Succeeded.Should().BeTrue();

        var users = Open(host).Users();
        var stored = (await users.FindByIdAsync(user.Id.ToString()))!;
        (await users.GetRolesAsync(stored)).Should().BeEquivalentTo([editors.Name, readers.Name]);
        (await users.IsInRoleAsync(stored, editors.Name!)).Should().BeTrue();
        (await users.GetUsersInRoleAsync(readers.Name!)).Select(member => member.Id).Should().Equal(user.Id);
        (await users.AddToRoleAsync(stored, editors.Name!)).Errors.Should().ContainSingle()
            .Which.Code.Should().Be(nameof(IdentityErrorDescriber.UserAlreadyInRole));
        (await users.RemoveFromRoleAsync(stored, editors.Name!)).Succeeded.Should().BeTrue();

        (await Open(host).Users().GetRolesAsync(stored)).Should().Equal(readers.Name);
        var missing = () => users.AddToRoleAsync(stored, "no-such-role");
        await missing.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Spec0139_FR001_ARole_IsRenamed_KeepsItsClaims_AndIsDeleted() {
        var host = await HostAsync();
        var role = await Open(host).NewRoleAsync(new Claim("permission", "a.read"), new Claim("permission", "a.write"));

        var roles = Open(host).Roles();
        var stored = (await roles.FindByNameAsync(role.Name!))!;
        (await roles.RemoveClaimAsync(stored, new Claim("permission", "a.write"))).Succeeded.Should().BeTrue();
        stored.Name = role.Name + "2";
        (await roles.UpdateAsync(stored)).Succeeded.Should().BeTrue();

        roles = Open(host).Roles();
        (await roles.RoleExistsAsync(role.Name!)).Should().BeFalse();
        stored = (await roles.FindByIdAsync(role.Id.ToString()))!;
        stored.Name.Should().Be(role.Name + "2");
        (await roles.GetClaimsAsync(stored)).Select(claim => claim.Value).Should().Equal("a.read");
        (await roles.DeleteAsync(stored)).Succeeded.Should().BeTrue();
        (await Open(host).Roles().FindByIdAsync(role.Id.ToString())).Should().BeNull();
    }

    [Fact]
    public async Task Spec0139_FR001_Claims_AreAddedReplacedAndRemoved() {
        var host = await HostAsync();
        var scope = Open(host);
        var user = await scope.SignUpAsync();
        var mark = Guid.CreateVersion7().ToString();
        await scope.Users().AddClaimsAsync(user, [new Claim("team", mark), new Claim("site", "north")]);

        var users = Open(host).Users();
        (await users.GetUsersForClaimAsync(new Claim("team", mark))).Should().ContainSingle().Which.Id.Should().Be(user.Id);
        (await users.ReplaceClaimAsync(user, new Claim("site", "north"), new Claim("site", "south"))).Succeeded.Should().BeTrue();
        (await users.RemoveClaimAsync(user, new Claim("team", mark))).Succeeded.Should().BeTrue();

        var claims = await Open(host).Users().GetClaimsAsync(user);
        claims.Select(claim => (claim.Type, claim.Value)).Should().Equal(("site", "south"));
    }

    [Fact]
    public async Task Spec0139_FR001_AnExternalLogin_FindsItsUser_AndBelongsToOneOnly() {
        var host = await HostAsync();
        var scope = Open(host);
        var user = await scope.SignUpAsync();
        var other = await scope.SignUpAsync();
        var login = new UserLoginInfo("example", Guid.CreateVersion7().ToString(), "Example");
        (await scope.Users().AddLoginAsync(user, login)).Succeeded.Should().BeTrue();

        var users = Open(host).Users();
        (await users.FindByLoginAsync(login.LoginProvider, login.ProviderKey))!.Id.Should().Be(user.Id);
        (await users.AddLoginAsync(other, login)).Errors.Should().ContainSingle()
            .Which.Code.Should().Be(nameof(IdentityErrorDescriber.LoginAlreadyAssociated));
        (await users.GetLoginsAsync(user)).Should().ContainSingle().Which.ProviderDisplayName.Should().Be("Example");
        var signIn = Open(host).SignIn<SqlUser>();
        (await signIn.ExternalLoginSignInAsync(login.LoginProvider, login.ProviderKey, false)).Succeeded.Should().BeTrue();

        (await users.RemoveLoginAsync(user, login.LoginProvider, login.ProviderKey)).Succeeded.Should().BeTrue();
        (await Open(host).Users().FindByLoginAsync(login.LoginProvider, login.ProviderKey)).Should().BeNull();
    }

    [Fact]
    public async Task Spec0139_FR001_ATokenConfirmsTheEmail_AndAnotherResetsThePasswordOnce() {
        var host = await HostAsync();
        var user = await Open(host).SignUpAsync(PostgreSqlIdentityFixture.NewPassword());
        var replacement = PostgreSqlIdentityFixture.NewPassword();

        var users = Open(host).Users();
        var stored = (await users.FindByIdAsync(user.Id.ToString()))!;
        var confirm = await users.GenerateEmailConfirmationTokenAsync(stored);
        (await users.ConfirmEmailAsync(stored, confirm)).Succeeded.Should().BeTrue();
        var reset = await users.GeneratePasswordResetTokenAsync(stored);
        (await users.ResetPasswordAsync(stored, reset, replacement)).Succeeded.Should().BeTrue();

        users = Open(host).Users();
        stored = (await users.FindByIdAsync(user.Id.ToString()))!;
        stored.EmailConfirmed.Should().BeTrue();
        (await users.CheckPasswordAsync(stored, replacement)).Should().BeTrue();
        // The reset changed the security stamp, which the token carries.
        (await users.ResetPasswordAsync(stored, reset, PostgreSqlIdentityFixture.NewPassword())).Errors.Should().ContainSingle()
            .Which.Code.Should().Be(nameof(IdentityErrorDescriber.InvalidToken));
    }

    [Fact]
    public async Task Spec0139_FR001_StoredTokens_AreSetOverwrittenAndRemoved() {
        var host = await HostAsync();
        var scope = Open(host);
        var user = await scope.SignUpAsync();
        await scope.Users().SetAuthenticationTokenAsync(user, "example", "refresh", "first");
        await scope.Users().SetAuthenticationTokenAsync(user, "example", "refresh", "second");

        var users = Open(host).Users();
        (await users.GetAuthenticationTokenAsync(user, "example", "refresh")).Should().Be("second");
        (await users.GetAuthenticationTokenAsync(user, "example", "access")).Should().BeNull();
        var stored = (await users.FindByIdAsync(user.Id.ToString()))!;
        (await users.RemoveAuthenticationTokenAsync(stored, "example", "refresh")).Succeeded.Should().BeTrue();
        (await Open(host).Users().GetAuthenticationTokenAsync(user, "example", "refresh")).Should().BeNull();
    }

    [Fact]
    public async Task Spec0139_FR001_TheSecondFactor_IsAskedFor_AndARecoveryCodeWorksOnce() {
        var host = await HostAsync();
        var password = PostgreSqlIdentityFixture.NewPassword();
        var user = await Open(host).SignUpAsync(password);

        var users = Open(host).Users();
        var stored = (await users.FindByIdAsync(user.Id.ToString()))!;
        (await users.ResetAuthenticatorKeyAsync(stored)).Succeeded.Should().BeTrue();
        (await users.SetTwoFactorEnabledAsync(stored, true)).Succeeded.Should().BeTrue();
        var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(stored, 3))!.ToArray();

        users = Open(host).Users();
        stored = (await users.FindByIdAsync(user.Id.ToString()))!;
        (await users.GetAuthenticatorKeyAsync(stored)).Should().NotBeNullOrEmpty();
        (await Open(host).SignIn<SqlUser>().PasswordSignInAsync(user.UserName!, password, false, false))
            .RequiresTwoFactor.Should().BeTrue();
        (await users.RedeemTwoFactorRecoveryCodeAsync(stored, codes[0])).Succeeded.Should().BeTrue();
        (await users.RedeemTwoFactorRecoveryCodeAsync(stored, codes[0])).Succeeded.Should().BeFalse();
        (await Open(host).Users().CountRecoveryCodesAsync(stored)).Should().Be(2);
    }

    [Fact]
    public async Task Spec0139_FR001_ARecoveryCode_IsRedeemedByOneOfTwoRequests() {
        var host = await HostAsync();
        var scope = Open(host);
        var user = await scope.SignUpAsync();
        var code = (await scope.Users().GenerateNewTwoFactorRecoveryCodesAsync(user, 1))!.Single();

        var first = Open(host).Users();
        var second = Open(host).Users();
        var firstRead = (await first.FindByIdAsync(user.Id.ToString()))!;
        var secondRead = (await second.FindByIdAsync(user.Id.ToString()))!;

        (await first.RedeemTwoFactorRecoveryCodeAsync(firstRead, code)).Succeeded.Should().BeTrue();
        (await second.RedeemTwoFactorRecoveryCodeAsync(secondRead, code)).Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0139_FR001_APasskey_IsStoredFoundUpdatedAndRemoved_AndStaysWithItsUser() {
        var host = await HostAsync();
        var scope = Open(host);
        var user = await scope.SignUpAsync();
        var other = await scope.SignUpAsync();
        var credential = Guid.CreateVersion7().ToByteArray();
        (await scope.Users().AddOrUpdatePasskeyAsync(user, Passkey(credential, 1))).Succeeded.Should().BeTrue();
        (await scope.Users().AddOrUpdatePasskeyAsync(user, Passkey(credential, 7))).Succeeded.Should().BeTrue();

        var users = Open(host).Users();
        (await users.FindByPasskeyIdAsync(credential))!.Id.Should().Be(user.Id);
        (await users.GetPasskeyAsync(user, credential)).Should().BeEquivalentTo(Passkey(credential, 7));
        (await users.GetPasskeyAsync(other, credential)).Should().BeNull();
        var taken = () => users.AddOrUpdatePasskeyAsync(other, Passkey(credential, 9));
        await taken.Should().ThrowAsync<InvalidOperationException>();

        var stored = (await users.FindByIdAsync(user.Id.ToString()))!;
        (await users.GetPasskeysAsync(stored)).Should().ContainSingle().Which.SignCount.Should().Be(7);
        (await users.RemovePasskeyAsync(stored, credential)).Succeeded.Should().BeTrue();
        (await Open(host).Users().FindByPasskeyIdAsync(credential)).Should().BeNull();
    }

    internal static UserPasskeyInfo Passkey(byte[] credential, uint signCount) {
        return new UserPasskeyInfo(credential, [1, 2, 3], new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero), signCount,
            ["internal", "hybrid"], isUserVerified: true, isBackupEligible: true, isBackedUp: false, [4, 5], [6]) { Name = "Phone" };
    }

    [Fact]
    public async Task Spec0139_FR002_TheApplicationsOwnColumn_IsWrittenAndReadWithTheUser() {
        var host = await HostAsync();
        var scope = Open(host);
        var user = await scope.SignUpAsync();
        user.DisplayName = "Jane Doe";
        (await scope.Users().UpdateAsync(user)).Succeeded.Should().BeTrue();

        var other = Open(host);
        (await other.Users().FindByIdAsync(user.Id.ToString()))!.DisplayName.Should().Be("Jane Doe");
        // The same record serves the application's own queries.
        var rows = await other.Session.QueryAsync<SqlUser>($"{SqlUser.Select} WHERE id = {user.Id}", Ct);
        rows.Should().ContainSingle().Which.DisplayName.Should().Be("Jane Doe");
    }

    [Fact]
    public async Task Spec0139_FR004_ASecondWriterOfTheSameUser_FailsWithConcurrencyFailure_AndWritesNothing() {
        var host = await HostAsync();
        var user = await Open(host).SignUpAsync();
        var users = Open(host).Users();
        var stale = (await users.FindByIdAsync(user.Id.ToString()))!;
        var stamp = stale.ConcurrencyStamp;

        var scope = Open(host);
        var fresh = (await scope.Users().FindByIdAsync(user.Id.ToString()))!;
        (await scope.Users().SetPhoneNumberAsync(fresh, "1")).Succeeded.Should().BeTrue();

        var claim = await users.AddClaimAsync(stale, new Claim("team", "blue"));
        var delete = await users.DeleteAsync(stale);

        claim.Errors.Should().ContainSingle().Which.Code.Should().Be(nameof(IdentityErrorDescriber.ConcurrencyFailure));
        delete.Errors.Should().ContainSingle().Which.Code.Should().Be(nameof(IdentityErrorDescriber.ConcurrencyFailure));
        stale.ConcurrencyStamp.Should().Be(stamp);
        (await Open(host).Users().GetClaimsAsync(user)).Should().BeEmpty();

        // The refused change is gone: a later update of the same instance does not carry it.
        stale.ConcurrencyStamp = fresh.ConcurrencyStamp;
        (await users.UpdateAsync(stale)).Succeeded.Should().BeTrue();
        (await Open(host).Users().GetClaimsAsync(user)).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0139_FR004_ASecondWriterOfTheSameRole_FailsWithConcurrencyFailure() {
        var host = await HostAsync();
        var role = await Open(host).NewRoleAsync();
        var stale = (await Open(host).Roles().FindByIdAsync(role.Id.ToString()))!;
        var first = Open(host).Roles();
        (await first.AddClaimAsync((await first.FindByIdAsync(role.Id.ToString()))!, new Claim("a", "b"))).Succeeded.Should().BeTrue();

        var second = await Open(host).Roles().AddClaimAsync(stale, new Claim("c", "d"));

        second.Errors.Should().ContainSingle().Which.Code.Should().Be(nameof(IdentityErrorDescriber.ConcurrencyFailure));
        (await Open(host).Roles().GetClaimsAsync(role)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0139_FR005_ANameTakenAtTheSameMoment_IsAnIdentityError_AlsoInsideAUnitOfWork(bool ambient) {
        var host = await HostAsync();
        var taken = await Open(host).SignUpAsync();
        var role = await Open(host).NewRoleAsync();
        var scope = Open(host);
        await using var transaction = ambient ? await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct) : null;

        // Straight to the stores: the managers look the name up first, and this is the request that looked too early.
        var user = await scope.Get<IUserStore<SqlUser>>().CreateAsync(
            new SqlUser { UserName = taken.UserName, NormalizedUserName = taken.NormalizedUserName }, Ct);
        var twin = await scope.Get<IRoleStore<SqlRole>>().CreateAsync(
            new SqlRole { Name = role.Name, NormalizedName = role.NormalizedName }, Ct);
        // The transaction still works.
        var after = await scope.SignUpAsync();
        after.NormalizedUserName = taken.NormalizedUserName;
        var renamed = await scope.Get<IUserStore<SqlUser>>().UpdateAsync(after, Ct);
        if (transaction is not null) await transaction.CommitAsync(Ct);

        user.Errors.Should().ContainSingle().Which.Code.Should().Be(nameof(IdentityErrorDescriber.DuplicateUserName));
        twin.Errors.Should().ContainSingle().Which.Code.Should().Be(nameof(IdentityErrorDescriber.DuplicateRoleName));
        renamed.Errors.Should().ContainSingle().Which.Code.Should().Be(nameof(IdentityErrorDescriber.DuplicateUserName));
        (await Open(host).Users().FindByIdAsync(after.Id.ToString())).Should().NotBeNull();
    }

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0139_FR003_AUserAndABusinessRow_CommitOrRollBackTogether(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var tag = Guid.CreateVersion7().ToString();

        var abandoned = Open(host);
        SqlUser user;
        await using (await abandoned.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            user = await abandoned.SignUpAsync(PostgreSqlIdentityFixture.NewPassword());
            (await abandoned.Users().AddClaimAsync(user, new Claim("team", "blue"))).Succeeded.Should().BeTrue();
            await abandoned.WriteBusinessRowAsync(tag, Ct);
        }

        (await Open(host).Users().FindByIdAsync(user.Id.ToString())).Should().BeNull();
        (await host.CountBusinessRowsAsync(tag)).Should().Be(0);

        var kept = Open(host);
        await using (var transaction = await kept.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            user = await kept.SignUpAsync();
            await kept.WriteBusinessRowAsync(tag, Ct);
            await transaction.CommitAsync(Ct);
        }

        (await Open(host).Users().FindByIdAsync(user.Id.ToString())).Should().NotBeNull();
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0139_FR014_QueryingAllUsersAsLinq_SaysItIsNotSupported() {
        var host = await HostAsync();
        var scope = Open(host);

        scope.Users().SupportsQueryableUsers.Should().BeFalse();
        scope.Roles().SupportsQueryableRoles.Should().BeFalse();
        scope.Users().Invoking(static users => users.Users).Should().Throw<NotSupportedException>();
    }

    [Fact]
    public async Task Spec0139_FR011_ThePrincipalDirectory_AgreesWithThePrincipalIdentityBuilds() {
        var host = await HostAsync();
        var scope = Open(host);
        var role = await scope.NewRoleAsync(new Claim("permission", "contacts.read"));
        var user = await scope.SignUpAsync();
        await scope.SignUpAsync();
        await scope.Users().AddToRoleAsync(user, role.Name!);
        await scope.Users().AddClaimAsync(user, new Claim("permission", "contacts.write"));

        scope = Open(host);
        var principal = await scope.Get<IUserClaimsPrincipalFactory<SqlUser>>()
            .CreateAsync((await scope.Users().FindByIdAsync(user.Id.ToString()))!);
        var directory = scope.Get<ISqlPrincipalDirectory<Guid>>();
        var roles = await scope.Session.QueryValuesAsync<string>(
            $"SELECT held.role FROM ({directory.Roles}) held WHERE held.principal_id = {user.Id}", Ct);
        var permissions = await scope.Session.QueryValuesAsync<string>(
            $"SELECT held.value FROM ({directory.Claims}) held WHERE held.principal_id = {user.Id} AND held.type = 'permission'", Ct);

        roles.Should().BeEquivalentTo(principal.FindAll(ClaimTypes.Role).Select(static claim => claim.Value));
        permissions.Should().BeEquivalentTo(principal.FindAll("permission").Select(static claim => claim.Value))
            .And.HaveCount(2);
        directory.Grants.Should().NotBeNull();
    }
}

/// <summary>The people directory's contract against the one over the Identity tables on the SQL session (spec 0139, FR-010).</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlIdentityPeopleDirectoryTests(PostgreSqlIdentityFixture fixture)
    : PeopleDirectoryContract, IClassFixture<PostgreSqlIdentityFixture> {
    protected override async ValueTask<Cast> ArrangeAsync() {
        var scope = (await fixture.GetHostAsync(StoreHost.Sql)).CreateScope();
        var suffix = Guid.CreateVersion7().ToString("N");
        var finance = await RoleAsync(scope, "Finance", suffix);
        var staff = await RoleAsync(scope, "Staff", suffix);
        var jane = await scope.SignUpAsync();
        jane.DisplayName = "Jane Doe";
        (await scope.Users().UpdateAsync(jane)).ThrowOnFailure();
        var sam = await scope.SignUpAsync();
        sam.DisplayName = "Sam Roe";
        (await scope.Users().UpdateAsync(sam)).ThrowOnFailure();
        await scope.Session.ExecuteAsync(
            $"INSERT INTO user_roles (user_id, role_id) VALUES ({jane.Id}, {finance.Id}), ({jane.Id}, {staff.Id})", Ct);
        return new Cast(scope.Get<Elarion.Abstractions.Identity.IPeopleDirectory>(), jane.Id.ToString(), sam.Id.ToString(),
            finance.Id.ToString(), staff.Id.ToString(), Guid.CreateVersion7().ToString());
    }

    // The normalized name is unique and the shown one is the contract's.
    private static async Task<SqlRole> RoleAsync(StoreTestScope scope, string name, string suffix) {
        var role = new SqlRole { Name = name, NormalizedName = $"{name}-{suffix}".ToUpperInvariant() };
        (await scope.Get<IRoleStore<SqlRole>>().CreateAsync(role, Ct)).ThrowOnFailure();
        return role;
    }

    [Fact]
    public async Task Spec0139_FR010_AnIdIsAnsweredAsSpelled_AndOneThatIsNoKeyIsAbsent() {
        var cast = await ArrangeAsync();
        var upper = cast.Jane.ToUpperInvariant();

        var people = await cast.Directory.FindPeopleAsync([upper, cast.Jane, "not-a-guid"], Ct);

        people.Keys.Should().BeEquivalentTo([upper, cast.Jane]);
        (await cast.Directory.GroupsOfAsync(["not-a-guid"], Ct)).Should().BeEmpty();
    }
}
