using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.AppPasswords;
using Elarion.AppPasswords.AspNetCore;
using Elarion.Identity;
using Elarion.Tests.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.AppPasswords;

/// <summary>
/// What an app password, an API token or a service account has open ends once it signs in no longer (spec 0141, FR-007, FR-008,
/// FR-012, FR-013 and FR-017). The principals come from the real authentication scheme.
/// </summary>
public abstract class AppPasswordSignInScenarios {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Two nodes of one deployment: the credentials change on one, and the other has something open.</summary>
    private protected abstract Task<SignInNodes> StartAsync(Action<IServiceCollection>? configure = null);

    public enum Withdrawal { Revoke, RevokeAny, RevokeAllHeld, RevokeAnyHeld, Rotate }

    [Theory]
    [InlineData(Withdrawal.Revoke)]
    [InlineData(Withdrawal.RevokeAny)]
    [InlineData(Withdrawal.RevokeAllHeld)]
    [InlineData(Withdrawal.RevokeAnyHeld)]
    [InlineData(Withdrawal.Rotate)]
    public async Task Spec0141_FR007_FR012_AWithdrawnAppPassword_EndsWhatItOpened_AndNotWhatAnotherOneOfThePersonDid(
        Withdrawal withdrawal) {
        await using var nodes = await StartAsync();
        var userId = NewId();
        var holder = new AppPasswordHolder("session", NewId());
        var phone = await nodes.CreateAsync(AppPasswordOwner.User(userId), new AppPasswordCreateOptions { Holder = holder });
        var laptop = await nodes.CreateAsync(AppPasswordOwner.User(userId));
        using var ofPhone = await nodes.OpenAsync(phone);
        using var ofLaptop = await nodes.OpenAsync(laptop);

        await using (var scope = nodes.Changing.CreateAsyncScope()) {
            var appPasswords = scope.ServiceProvider.GetRequiredService<IAppPasswords>();
            switch (withdrawal) {
                case Withdrawal.Revoke:
                    (await appPasswords.RevokeAsync(userId, phone.Password.Id, Ct)).IsSuccess.Should().BeTrue();
                    break;
                case Withdrawal.RevokeAny:
                    (await appPasswords.RevokeAnyAsync(phone.Password.Id, Ct)).IsSuccess.Should().BeTrue();
                    break;
                case Withdrawal.RevokeAllHeld:
                    (await appPasswords.RevokeAllAsync(AppPasswordOwner.User(userId), holder, Ct)).Should().Be(1);
                    break;
                case Withdrawal.RevokeAnyHeld:
                    (await appPasswords.RevokeAnyAsync(holder, Ct)).Should().Be(1);
                    break;
                default:
                    (await appPasswords.RotateAsync(AppPasswordOwner.User(userId), phone.Password.Id,
                        new AppPasswordRotateOptions { Overlap = TimeSpan.Zero }, Ct)).IsSuccess.Should().BeTrue();
                    break;
            }
        }

        await SignInScript.Eventually(() => ofPhone!.Ended.IsCancellationRequested, TimeSpan.FromSeconds(1));
        ofLaptop!.Ended.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0141_FR012_ARotatedOne_KeepsWhatItOpened_UntilItsOverlapIsOver_AndItsSuccessorStays() {
        await using var nodes = await StartAsync();
        var owner = AppPasswordOwner.User(NewId());
        var issued = await nodes.CreateAsync(owner);
        using var old = await nodes.OpenAsync(issued);
        AppPasswordIssued next;
        await using (var scope = nodes.Changing.CreateAsyncScope())
            next = (await scope.ServiceProvider.GetRequiredService<IAppPasswords>().RotateAsync(owner, issued.Password.Id,
                new AppPasswordRotateOptions { Overlap = TimeSpan.FromHours(1) }, Ct)).Value;
        using var successor = await nodes.OpenAsync(next);

        nodes.Time.Advance(TimeSpan.FromMinutes(59));
        nodes.Asking.Listening();
        await Task.Delay(200, Ct);
        old!.Ended.IsCancellationRequested.Should().BeFalse("it is still accepted");

        nodes.Time.Advance(TimeSpan.FromMinutes(1));
        nodes.Time.Advance(TimeSpan.FromSeconds(50));
        await SignInScript.Eventually(() => old.Ended.IsCancellationRequested);
        successor!.Ended.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0141_FR008_FR012_AnExpiredOne_EndsWithinAMinute_WithoutANotice() {
        await using var nodes = await StartAsync();
        var owner = AppPasswordOwner.User(NewId());
        var issued = await nodes.CreateAsync(owner,
            new AppPasswordCreateOptions { ExpiresAt = nodes.Time.GetUtcNow().AddMinutes(10) });
        var lasting = await nodes.CreateAsync(owner);
        using var open = await nodes.OpenAsync(issued);
        using var other = await nodes.OpenAsync(lasting);

        nodes.Time.Advance(TimeSpan.FromMinutes(11));

        await SignInScript.Eventually(() => open!.Ended.IsCancellationRequested);
        other!.Ended.IsCancellationRequested.Should().BeFalse();
    }

    public enum AccountChange { Disable, Delete, LoseRole, LosePermission, RefuseAppPasswords }

    [Theory]
    [InlineData(AccountChange.Disable)]
    [InlineData(AccountChange.Delete)]
    [InlineData(AccountChange.LoseRole)]
    [InlineData(AccountChange.LosePermission)]
    [InlineData(AccountChange.RefuseAppPasswords)]
    public async Task Spec0141_FR007_FR013_AServiceAccount_EndsWhatItHasOpen_AndSignsInAgainWithoutWhatItLost(
        AccountChange change) {
        await using var nodes = await StartAsync();
        var account = await nodes.CreateAccountAsync(new ServiceAccountDetails {
            Name = "a" + NewId(), Roles = ["deployer", "reader"], Permissions = ["site.deploy", "site.read"],
        });
        var token = await nodes.CreateAsync(AppPasswordOwner.ServiceAccount(account.Id));
        using var open = await nodes.OpenAsync(token);
        // FR-017: a person whose id has the same text.
        using var person = await nodes.OpenAsync(await nodes.CreateAsync(AppPasswordOwner.User(account.Id.ToString())));

        await nodes.ChangeAccountAsync(accounts => change switch {
            AccountChange.Disable => accounts.DisableAsync(account.Id, Ct),
            AccountChange.Delete => accounts.DeleteAsync(account.Id, Ct),
            // Both leave the other kind of right as it is.
            AccountChange.LoseRole => Untyped(accounts.UpdateAsync(account.Id, new ServiceAccountDetails {
                Name = account.Name, Roles = ["reader"], Permissions = account.Permissions,
            }, Ct)),
            AccountChange.LosePermission => Untyped(accounts.UpdateAsync(account.Id, new ServiceAccountDetails {
                Name = account.Name, Roles = account.Roles, Permissions = ["site.read"],
            }, Ct)),
            _ => Untyped(accounts.UpdateAsync(account.Id, new ServiceAccountDetails {
                Name = account.Name, Roles = account.Roles, Permissions = account.Permissions, AllowsAppPasswords = false,
            }, Ct)),
        });

        await SignInScript.Eventually(() => open!.Ended.IsCancellationRequested, TimeSpan.FromSeconds(1));
        person!.Ended.IsCancellationRequested.Should().BeFalse();
        if (change is not (AccountChange.LoseRole or AccountChange.LosePermission)) {
            (await nodes.SignInAsync(token)).Should().BeNull();
            return;
        }

        var principal = await nodes.SignInAsync(token);
        principal!.IsInRole("reader").Should().BeTrue();
        principal.IsInRole("deployer").Should().Be(change != AccountChange.LoseRole);
        principal.HasClaim("permission", "site.read").Should().BeTrue();
        principal.HasClaim("permission", "site.deploy").Should().Be(change != AccountChange.LosePermission);
        using var again = await nodes.OpenAsync(token);
        again.Should().NotBeNull();
    }

    [Fact]
    public async Task Spec0141_FR003_AServiceAccountThatGainsARoleAPermissionOrAnotherName_KeepsWhatItHasOpen() {
        await using var nodes = await StartAsync();
        var account = await nodes.CreateAccountAsync("reader");
        using var open = await nodes.OpenAsync(await nodes.CreateAsync(AppPasswordOwner.ServiceAccount(account.Id)));

        await nodes.ChangeAccountAsync(accounts => Untyped(accounts.UpdateAsync(account.Id,
            new ServiceAccountDetails { Name = account.Name + "-2", Roles = ["writer", "reader"], Permissions = ["site.read"] }, Ct)));
        nodes.Asking.Listening();
        await Task.Delay(300, Ct);

        open!.Ended.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0141_FR013_ARightTheApplicationLeftOutOrAdded_IsNoneTheAccountCanLose() {
        await using var nodes = await StartAsync(services => services.Configure<AppPasswordAuthenticationOptions>(
            AppPasswordAuthenticationDefaults.AuthenticationScheme, static options =>
                options.Events.OnCreateServiceAccountPrincipal = static context => ValueTask.FromResult<ClaimsPrincipal?>(
                    new ClaimsPrincipal(new ClaimsIdentity([
                        new Claim("sub", context.Match.UserId), new Claim(ClaimTypes.Role, "robot"),
                    ], "app")))));
        var account = await nodes.CreateAccountAsync(new ServiceAccountDetails {
            Name = "a" + NewId(), Roles = ["deployer"], Permissions = ["site.deploy"],
        });
        using var open = await nodes.OpenAsync(await nodes.CreateAsync(AppPasswordOwner.ServiceAccount(account.Id)));

        await nodes.ChangeAccountAsync(accounts => Untyped(accounts.UpdateAsync(account.Id,
            new ServiceAccountDetails { Name = account.Name, Roles = [] }, Ct)));
        nodes.Asking.Listening();
        await Task.Delay(300, Ct);

        open.Should().NotBeNull();
        open!.Ended.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task Spec0141_FR012_WhatTheApplicationsOwnVerifierAccepted_IsNotJudgedByTheStore() {
        await using var nodes = await StartAsync(services => services.Configure<AppPasswordAuthenticationOptions>(
            AppPasswordAuthenticationDefaults.AuthenticationScheme, static options =>
                options.Events.OnVerifyCredential = static _ => ValueTask.FromResult<AppPasswordMatch?>(new AppPasswordMatch {
                    Id = Guid.CreateVersion7().ToString(), UserId = "legacy-user", Scope = AppPasswordScope.Dav,
                })));

        using var open = await nodes.OpenAsync("anything");
        nodes.Asking.AskAgain("legacy-user");
        nodes.Asking.Listening();
        await Task.Delay(300, Ct);

        open.Should().NotBeNull("the store does not know it, and it is not the store's");
        open!.Ended.IsCancellationRequested.Should().BeFalse();
    }

    protected static string NewId() {
        return Guid.CreateVersion7().ToString("N");
    }

    private static async ValueTask<Result> Untyped<T>(ValueTask<Result<T>> call) {
        var result = await call;
        return result.IsSuccess ? Result.Success() : result.Error;
    }
}

/// <summary>The scenarios on the in-memory store: one node.</summary>
public sealed class InMemoryAppPasswordSignInTests : AppPasswordSignInScenarios {
    private protected override async Task<SignInNodes> StartAsync(Action<IServiceCollection>? configure = null) {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var services = new ServiceCollection().AddLogging().AddSingleton<TimeProvider>(time);
        services.AddElarionAppPasswords().AddElarionInMemoryAppPasswordStore();
        SignInNodes.AddScheme(services);
        configure?.Invoke(services);
        var provider = services.BuildServiceProvider();
        return new SignInNodes(provider, provider, time, await provider.StartSignInsAsync(), provider);
    }
}

/// <summary>The node where credentials change, and the one that has something open.</summary>
internal sealed class SignInNodes(IServiceProvider changing, IServiceProvider open, FakeTimeProvider time, OpenSignIns asking,
    params IAsyncDisposable[] owned) : IAsyncDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public IServiceProvider Changing => changing;

    public FakeTimeProvider Time => time;

    /// <summary>What asks again, on the node that has something open.</summary>
    public OpenSignIns Asking => asking;

    public static void AddScheme(IServiceCollection services) {
        services.AddAuthentication().AddElarionAppPasswordAuthentication(static options =>
            options.Events.OnCreatePrincipal = static context => ValueTask.FromResult<ClaimsPrincipal?>(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", context.Match.UserId)], "app"))));
    }

    public async Task<AppPasswordIssued> CreateAsync(AppPasswordOwner owner, AppPasswordCreateOptions? options = null) {
        await using var scope = changing.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IAppPasswords>()
            .CreateAsync(owner, "test", AppPasswordScope.Dav, options ?? new AppPasswordCreateOptions(), Ct)).Value;
    }

    public Task<ServiceAccount> CreateAccountAsync(params string[] roles) {
        return CreateAccountAsync(new ServiceAccountDetails { Name = "a" + Guid.CreateVersion7().ToString("N"), Roles = roles });
    }

    public async Task<ServiceAccount> CreateAccountAsync(ServiceAccountDetails details) {
        await using var scope = changing.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IServiceAccounts>().CreateAsync(details, Ct)).Value;
    }

    public async Task ChangeAccountAsync(Func<IServiceAccounts, ValueTask<Result>> change) {
        await using var scope = changing.CreateAsyncScope();
        (await change(scope.ServiceProvider.GetRequiredService<IServiceAccounts>())).IsSuccess.Should().BeTrue();
    }

    /// <summary>The principal the scheme makes of the app password on the node that has something open; null when refused.</summary>
    public Task<ClaimsPrincipal?> SignInAsync(AppPasswordIssued issued) {
        return SignInAsync(issued.Secret);
    }

    public async Task<IOpenSignIn?> OpenAsync(AppPasswordIssued issued) {
        return await OpenAsync(issued.Secret);
    }

    public async Task<IOpenSignIn?> OpenAsync(string secret) {
        var principal = await SignInAsync(secret);
        principal.Should().NotBeNull();
        return await asking.OpenAsync(principal!, "test", Ct);
    }

    private async Task<ClaimsPrincipal?> SignInAsync(string secret) {
        await using var scope = open.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Headers.Authorization =
            "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("user:" + secret));
        var result = await context.AuthenticateAsync(AppPasswordAuthenticationDefaults.AuthenticationScheme);
        return result.Principal;
    }

    public async ValueTask DisposeAsync() {
        await asking.StopAsync(CancellationToken.None);
        foreach (var each in owned) await each.DisposeAsync();
    }
}
