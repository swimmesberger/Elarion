using System.Net;
using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.AppPasswords;
using Elarion.AppPasswords.AspNetCore;
using Elarion.Identity;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.AppPasswords;

/// <summary>
/// What a service account may do beside its roles, and whether it takes app passwords (spec 0167, FR-001 and FR-002), over the in-memory store and through the real API token scheme. <c>PostgreSqlMachineCredentialTests</c> holds the
/// durable store to the same rules, <c>AppPasswordSignInScenarios</c> what an account has open.
/// </summary>
public sealed class ServiceAccountPermissionsTests {
    private const string Path = "/api/whoami";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0167_FR001_FR002_AnAccountMadeAsBefore_HasNoPermission_AndTakesAppPasswords() {
        var (accounts, appPasswords, _) = Create();

        var account = (await accounts.CreateAsync(new ServiceAccountDetails { Name = "build" }, Ct)).Value;

        account.Permissions.Should().BeEmpty();
        account.AllowsAppPasswords.Should().BeTrue();
        (await appPasswords.CreateAsync(AppPasswordOwner.ServiceAccount(account.Id), "CI", AppPasswordScope.Dav,
            cancellationToken: Ct)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0167_FR001_Permissions_AreKeptOnce_ReplacedByAnUpdate_AndCheckedForTheirForm() {
        var (accounts, _, _) = Create();
        var account = (await accounts.CreateAsync(new ServiceAccountDetails {
            Name = "agent", Permissions = ["mail.read", "drafts.write", "mail.read"],
        }, Ct)).Value;
        account.Permissions.Should().Equal("mail.read", "drafts.write");

        var updated = (await accounts.UpdateAsync(account.Id,
            new ServiceAccountDetails { Name = "agent", Permissions = ["mail.read"] }, Ct)).Value;
        updated.Permissions.Should().Equal("mail.read");

        ServiceAccountDetails[] invalid = [
            new() { Name = "a", Permissions = [" "] },
            new() { Name = "a", Permissions = [new string('p', ServiceAccountDetails.MaxPermissionLength + 1)] },
            new() {
                Name = "a",
                Permissions = [.. Enumerable.Range(0, ServiceAccountDetails.MaxPermissions + 1).Select(static i => $"p{i}")],
            },
        ];
        foreach (var details in invalid) {
            var create = async () => await accounts.CreateAsync(details, Ct);
            await create.Should().ThrowAsync<ArgumentException>();
        }
    }

    [Fact]
    public async Task Spec0167_FR002_AnAccountThatRefusesAppPasswords_GetsNone_AndTheOnesItOwnsStopWorking() {
        var (accounts, appPasswords, _) = Create();
        var details = new ServiceAccountDetails { Name = "agent" };
        var account = (await accounts.CreateAsync(details, Ct)).Value;
        var owner = AppPasswordOwner.ServiceAccount(account.Id);
        var issued = (await appPasswords.CreateAsync(owner, "CI", AppPasswordScope.Dav, cancellationToken: Ct)).Value;

        (await accounts.UpdateAsync(account.Id, details with { AllowsAppPasswords = false }, Ct)).Value
            .AllowsAppPasswords.Should().BeFalse();

        (await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct)).Should().BeNull();
        (await appPasswords.CreateAsync(owner, "Other", AppPasswordScope.Dav, cancellationToken: Ct)).Error.Code
            .Should().Be(ServiceAccountErrorCodes.AppPasswordsRefused);
        (await appPasswords.RotateAsync(owner, issued.Password.Id, cancellationToken: Ct)).Error.Code
            .Should().Be(ServiceAccountErrorCodes.AppPasswordsRefused);
        (await appPasswords.ListAsync(owner, Ct)).Should().ContainSingle().Which.LastUsedAt.Should().BeNull();

        (await accounts.UpdateAsync(account.Id, details, Ct)).IsSuccess.Should().BeTrue();
        (await appPasswords.VerifyAsync(issued.Secret, AppPasswordScope.Dav, Ct)).Should().NotBeNull();

        await accounts.UpdateAsync(account.Id, details with { AllowsAppPasswords = false }, Ct);
        (await appPasswords.RevokeAsync(owner, issued.Password.Id, Ct)).IsSuccess
            .Should().BeTrue("what is left can still be cleaned up");
    }

    [Fact]
    public async Task Spec0167_FR001_ThePrincipal_NeedsNoRequest_AndHasTheClaimTypesOfTheHost() {
        var (accounts, _, services) = Create(static services => {
            services.AddSingleton(new ClaimsCurrentUserOptions { UserIdClaimType = "uid", RoleClaimType = "groups" });
            services.AddElarionAuthorization(static options => options.GrantFromClaims("may"));
            services.AddScoped<IServiceAccountClaims, CostCenter>();
        });
        var account = (await accounts.CreateAsync(new ServiceAccountDetails {
            Name = "agent", Roles = ["clerk"], Permissions = ["mail.read", "drafts.write"],
            AllowsAppPasswords = false,
        }, Ct)).Value;
        var principals = services.GetRequiredService<IServiceAccountPrincipals>();

        var principal = (await principals.CreateAsync(account, "Agent", Ct))!;

        principal.Identity!.IsAuthenticated.Should().BeTrue();
        principal.Identity.AuthenticationType.Should().Be("Agent");
        principal.Identity.Name.Should().Be("agent");
        principal.FindFirst("uid")!.Value.Should().Be(account.Id.ToString());
        principal.IsInRole("clerk").Should().BeTrue();
        principal.FindAll("may").Select(static claim => claim.Value).Should().Equal("mail.read", "drafts.write");
        principal.FindFirst("cost_center")!.Value.Should().Be("agent-4711");
        CurrentUser(principal).IsServiceAccount().Should().BeTrue();

        (await principals.CreateAsync(account with { DisabledAt = DateTimeOffset.UtcNow }, "Agent", Ct)).Should().BeNull();
    }

    [Fact]
    public async Task Spec0167_FR001_ACallerSignedInAsTheAccount_HoldsItsPermissions_UnderTheCeilingOfTheToken() {
        ClaimsPrincipal? principal = null;
        await using var host = await StartAsync(options => options.Events.OnAuthenticated = context => {
            principal = context.Principal;
            return ValueTask.CompletedTask;
        });
        var (_, issued) = await CreateTokenAsync(host,
            new ServiceAccountDetails { Name = "agent", Permissions = ["ledger.read", "ledger.book"] });

        (await host.GetWithBearerAsync(Path, issued.Secret)).StatusCode.Should().Be(HttpStatusCode.OK);

        var user = CurrentUser(principal!);
        PermissionGrants.None.Holds(user, "ledger.read").Should().BeTrue();
        PermissionGrants.None.Holds(user, "ledger.book").Should().BeFalse("the token does not name it");
        PermissionGrants.None.Holds(user, "ledger.audit").Should().BeFalse("the account does not have it");
        principal!.FindAll(AppPasswordClaimTypes.PrincipalKind).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0167_FR001_ATokenThatNamesMoreThanTheAccountMay_GivesNoMore() {
        ClaimsPrincipal? principal = null;
        await using var host = await StartAsync(options => options.Events.OnAuthenticated = context => {
            principal = context.Principal;
            return ValueTask.CompletedTask;
        });
        var details = new ServiceAccountDetails { Name = "agent", Permissions = ["ledger.read"] };
        var (account, issued) = await CreateTokenAsync(host, details);
        await host.GetWithBearerAsync(Path, issued.Secret);
        PermissionGrants.None.Holds(CurrentUser(principal!), "ledger.read").Should().BeTrue();

        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IServiceAccounts>()
                .UpdateAsync(account.Id, details with { Permissions = [] }, Ct);
        await host.GetWithBearerAsync(Path, issued.Secret);

        PermissionGrants.None.Holds(CurrentUser(principal!), "ledger.read").Should().BeFalse();
    }

    [Fact]
    public async Task Spec0167_FR002_AnAccountThatRefusesAppPasswords_IsRefusedByTheScheme() {
        await using var host = await StartAsync();
        var details = new ServiceAccountDetails { Name = "agent" };
        var (account, issued) = await CreateTokenAsync(host, details);
        (await host.GetWithBearerAsync(Path, issued.Secret)).StatusCode.Should().Be(HttpStatusCode.OK);

        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IServiceAccounts>()
                .UpdateAsync(account.Id, details with { AllowsAppPasswords = false }, Ct);

        (await host.GetWithBearerAsync(Path, issued.Secret)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AHostWithCredentialsOfItsOwn_AndNoStore_SignsAServiceAccountIn() {
        var account = new ServiceAccount { Id = Guid.CreateVersion7(), Name = "robot", CreatedAt = DateTimeOffset.UtcNow };
        await using var host = await AppPasswordTestHost.StartAsync(configureApiTokens: options =>
            options.Events.OnVerifyCredential = _ => ValueTask.FromResult<AppPasswordMatch?>(new AppPasswordMatch {
                Id = "x", UserId = account.Id.ToString(), PrincipalKind = AppPasswordPrincipalKind.ServiceAccount,
                ServiceAccount = account, Scope = AppPasswordScope.Api("ledger.read"),
            }));

        (await host.GetWithBearerAsync(Path, "anything")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static ClaimsPrincipalCurrentUser CurrentUser(ClaimsPrincipal principal) {
        var user = new ClaimsPrincipalCurrentUser(new ClaimsCurrentUserOptions());
        user.Initialize(principal);
        return user;
    }

    private static Task<AppPasswordTestHost> StartAsync(Action<ApiTokenAuthenticationOptions>? configure = null) {
        return AppPasswordTestHost.StartAsync(
            static services => {
                services.AddElarionAppPasswords().AddElarionInMemoryAppPasswordStore();
                services.AddSingleton<IPermissionCatalog>(ApiTokenTests.Catalog());
            },
            configureApiTokens: configure ?? (static _ => { }));
    }

    private static async Task<(ServiceAccount Account, AppPasswordIssued Issued)> CreateTokenAsync(AppPasswordTestHost host,
        ServiceAccountDetails details) {
        await using var scope = host.Services.CreateAsyncScope();
        var account = (await scope.ServiceProvider.GetRequiredService<IServiceAccounts>().CreateAsync(details, Ct)).Value;
        var issued = (await scope.ServiceProvider.GetRequiredService<IAppPasswords>().CreateAsync(
            AppPasswordOwner.ServiceAccount(account.Id), "CI", AppPasswordScope.Api("ledger.read"), cancellationToken: Ct)).Value;
        return (account, issued);
    }

    private static (IServiceAccounts Accounts, IAppPasswords AppPasswords, IServiceProvider Services) Create(
        Action<IServiceCollection>? configure = null) {
        var collection = new ServiceCollection().AddLogging();
        configure?.Invoke(collection);
        var services = collection.AddElarionAppPasswords().AddElarionInMemoryAppPasswordStore()
            .BuildServiceProvider().CreateScope().ServiceProvider;
        return (services.GetRequiredService<IServiceAccounts>(), services.GetRequiredService<IAppPasswords>(), services);
    }

    private sealed class CostCenter : IServiceAccountClaims {
        public ValueTask<IReadOnlyList<Claim>> GetAsync(ServiceAccount account, CancellationToken cancellationToken = default) {
            return ValueTask.FromResult<IReadOnlyList<Claim>>([new Claim("cost_center", account.Name + "-4711")]);
        }
    }
}
