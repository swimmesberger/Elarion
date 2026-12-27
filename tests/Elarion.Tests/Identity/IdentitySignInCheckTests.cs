using System.Net;
using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.AppPasswords;
using Elarion.AppPasswords.AspNetCore;
using Elarion.AspNetCore.Identity;
using Elarion.EntityFrameworkCore.Identity;
using Elarion.Identity;
using Elarion.Tests.AppPasswords;
using Elarion.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.Identity;

/// <summary>
/// The sign-in check of ASP.NET Core Identity (spec 0141, FR-014 and FR-015) on Identity's own stores, managers and claims factory
/// over real PostgreSQL. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class IdentitySignInCheckTests(IdentitySignInFixture fixture) : IClassFixture<IdentitySignInFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0141_FR014_APersonWhoStillSignsIn_Stays_AlsoWithANewRoleAndClaim() {
        await using var host = await StartAsync();
        var (id, page) = await host.SignUpAsync(roles: "editor");

        (await host.EndedAsync(page)).Should().BeEmpty();
        await host.ChangeAsync(id, static async (users, user) => {
            await users.AddToRoleAsync(user, "reviewer");
            await users.AddClaimAsync(user, new Claim("color", "blue"));
        });

        (await host.EndedAsync(page)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("locked out")]
    [InlineData("deleted")]
    [InlineData("not confirmed")]
    [InlineData("lost a role")]
    [InlineData("new password")]
    [InlineData("signed out everywhere")]
    public async Task Spec0141_FR014_WhatEndsAPersonsSignIn(string change) {
        await using var host = await StartAsync();
        var (id, page) = await host.SignUpAsync(roles: ["editor", "reviewer"]);
        var (_, other) = await host.SignUpAsync(roles: "editor");

        await host.ChangeAsync(id, (users, user) => change switch {
            "locked out" => users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddYears(1)),
            "deleted" => users.DeleteAsync(user),
            "not confirmed" => Unconfirm(users, user),
            "lost a role" => users.RemoveFromRoleAsync(user, "editor"),
            "new password" => users.ChangePasswordAsync(user, IdentitySignInHost.Password, "Another1!"),
            _ => users.UpdateSecurityStampAsync(user),
        });

        (await host.EndedAsync(page, other)).Should().Equal(page);

        static Task<IdentityResult> Unconfirm(UserManager<ApplicationUser> users, ApplicationUser user) {
            user.EmailConfirmed = false;
            return users.UpdateAsync(user);
        }
    }

    [Fact]
    public async Task Spec0141_FR014_AnAppPassword_OutlivesANewPassword_AndNotALockout() {
        await using var host = await StartAsync();
        var (id, page) = await host.SignUpAsync();
        var token = await host.SignInWithAppPasswordAsync(id);
        token.HasClaim(static claim => claim.Type == AppPasswordClaimTypes.Id).Should().BeTrue();
        IdentitySignInCheck<ApplicationUser>.AppPasswordIdClaimType.Should().Be(AppPasswordClaimTypes.Id);

        await host.ChangeAsync(id, static (users, user) => users.ChangePasswordAsync(user, IdentitySignInHost.Password, "Another1!"));
        (await host.EndedAsync(page, token)).Should().Equal(page);

        await host.ChangeAsync(id, static (users, user) => users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddYears(1)));
        (await host.EndedAsync(token)).Should().Equal(token);
    }

    [Fact]
    public async Task Spec0141_FR014_ARoleThatIdentityDoesNotStore_EndsNothing() {
        await using var host = await StartAsync();
        var (_, page) = await host.SignUpAsync(roles: "editor");
        // As a claims transformation adds it, to Identity's own identity or to one beside it.
        ((ClaimsIdentity)page.Identity!).AddClaim(new Claim(ClaimTypes.Role, "on-duty"));
        page.AddIdentity(new ClaimsIdentity([new Claim(ClaimTypes.Role, "reviewer")], "application"));

        (await host.EndedAsync(page)).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0141_FR014_PrincipalsOfOthers_AreNotNamed() {
        await using var host = await StartAsync();
        var (id, _) = await host.SignUpAsync();
        await host.ChangeAsync(id, static (users, user) => users.DeleteAsync(user));
        var sameId = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], "proxy"));

        (await host.EndedAsync(sameId, new ClaimsPrincipal(new ClaimsIdentity()))).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0141_FR015_TheApplicationsRule_EndsAPersonAsWell_AndEveryRuleCounts() {
        var closed = "";
        await using var host = await StartAsync(services => services
            .AddElarionIdentitySignInCheck<ApplicationUser, ApplicationRole>(static (_, _) => ValueTask.FromResult(true))
            .AddElarionIdentitySignInCheck<ApplicationUser, ApplicationRole>((user, scope) => {
                scope.GetRequiredService<UserManager<ApplicationUser>>().Should().NotBeNull();
                return ValueTask.FromResult(user.Id.ToString() != closed);
            }));
        var (id, page) = await host.SignUpAsync();

        (await host.EndedAsync(page)).Should().BeEmpty();
        closed = id;

        (await host.EndedAsync(page)).Should().Equal(page);
    }

    [Fact]
    public async Task Spec0141_FR015_WithoutTheRoleType_AHostWithRolesDoesNotStart() {
        var services = new ServiceCollection();
        services.AddElarionIdentitySignInCheck<ApplicationUser>();
        services.AddIdentityCore<ApplicationUser>();
        await using (var withoutRoles = services.BuildServiceProvider())
            foreach (var start in withoutRoles.GetServices<IHostedService>()) await start.StartAsync(Ct);

        services.AddIdentityCore<ApplicationUser>().AddRoles<ApplicationRole>();
        await using var withRoles = services.BuildServiceProvider();
        var starting = async () => {
            foreach (var start in withRoles.GetServices<IHostedService>()) await start.StartAsync(Ct);
        };

        await starting.Should().ThrowAsync<InvalidOperationException>().WithMessage("*AddElarionIdentitySignInCheck<TUser, TRole>()*");
    }

    [Fact]
    public async Task Spec0141_FR009_FR014_ALockedOutPersonsStream_Ends_AndTheCookieOpensItNoMore() {
        await using var host = await StartAsync();
        var (id, _) = await host.SignUpAsync();
        using var browser = await host.SignInBrowserAsync(id);
        using var open = await browser.GetAsync("/open", HttpCompletionOption.ResponseHeadersRead, Ct);
        open.StatusCode.Should().Be(HttpStatusCode.OK);

        await host.ChangeAsync(id, static (users, user) => users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddYears(1)));
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ISignIns>().ChangedAsync(id, Ct);

        var reading = async () => await open.Content.ReadAsStringAsync(Ct).WaitAsync(TimeSpan.FromSeconds(15), Ct);
        await reading.Should().ThrowAsync<HttpRequestException>("the answer breaks off");
        // Identity accepts the cookie until its interval is over, and a stream is refused all the same.
        (await browser.GetAsync("/whoami", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await browser.GetAsync("/open", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Spec0141_FR008_FR014_WithoutANotice_ALockoutEndsWhatIsOpenWithinAMinute() {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var host = await StartAsync(services =>
            services.AddSingleton(provider => ActivatorUtilities.CreateInstance<OpenSignIns>(provider, time)));
        var (id, page) = await host.SignUpAsync();
        using var open = await host.Services.GetRequiredService<IOpenSignIns>().OpenAsync(page, "a page", Ct);
        open.Should().NotBeNull();

        await host.ChangeAsync(id, static (users, user) => users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddYears(1)));
        time.Advance(TimeSpan.FromSeconds(59));

        await SignInScript.Eventually(() => open!.Ended.IsCancellationRequested);
    }

    private async Task<IdentitySignInHost> StartAsync(Action<IServiceCollection>? configure = null) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        return await IdentitySignInHost.StartAsync(fixture.ConnectionString, configure);
    }
}

/// <summary>A web application with <c>AddElarionIdentity</c>, app passwords and an endpoint that stays open.</summary>
internal sealed class IdentitySignInHost(WebApplication app, string address) : IAsyncDisposable {
    public const string Password = "Passw0rd!";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public IServiceProvider Services => app.Services;

    public static async Task<IdentitySignInHost> StartAsync(string connectionString, Action<IServiceCollection>? configure) {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddDbContext<SignInDbContext>(options => options.UseNpgsql(connectionString));
        builder.Services.AddElarionIdentity<ApplicationUser, ApplicationRole, SignInDbContext>(
            static options => options.SignIn.RequireConfirmedEmail = true);
        builder.Services.AddSingleton<IPermissionCatalog>(ApiTokenTests.Catalog());
        builder.Services.AddElarionAppPasswords().AddElarionInMemoryAppPasswordStore();
        builder.Services.AddElarionIdentityAppPasswordPrincipals<ApplicationUser>();
        builder.Services.AddAuthentication().AddElarionApiTokenAuthentication();
        builder.Services.AddAuthorization();
        configure?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/sign-in/{id}", static async (string id, SignInManager<ApplicationUser> signIn) => {
            var user = await signIn.UserManager.FindByIdAsync(id);
            await signIn.SignInAsync(user!, isPersistent: false);
        });
        app.MapGet("/whoami", static (HttpContext context) => context.User.Identity!.Name).RequireAuthorization();
        app.MapGet("/open", static async (HttpContext context, IOpenSignIns openSignIns) => {
            using var open = await openSignIns.OpenAsync(context.User, "a test's answer", context.RequestAborted);
            if (open is null) {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await using var ending = open.Ended.Register(context.Abort);
            await context.Response.WriteAsync("open\n", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await Task.Delay(Timeout.Infinite, context.RequestAborted).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }).RequireAuthorization();
        await app.StartAsync(Ct);
        return new IdentitySignInHost(app,
            app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
    }

    /// <summary>Creates a confirmed person and answers the principal that Identity makes for the cookie.</summary>
    public async Task<(string Id, ClaimsPrincipal Page)> SignUpAsync(params string[] roles) {
        await using var scope = Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var name = $"{Guid.CreateVersion7():N}@example.com";
        var user = new ApplicationUser { Id = Guid.CreateVersion7(), UserName = name, Email = name, EmailConfirmed = true };
        (await users.CreateAsync(user, Password)).Succeeded.Should().BeTrue();
        if (roles.Length > 0) (await users.AddToRolesAsync(user, roles)).Succeeded.Should().BeTrue();
        var page = await scope.ServiceProvider.GetRequiredService<SignInManager<ApplicationUser>>().CreateUserPrincipalAsync(user);
        roles.Should().AllSatisfy(role => page.IsInRole(role).Should().BeTrue());
        return (user.Id.ToString(), page);
    }

    public async Task ChangeAsync(string id, Func<UserManager<ApplicationUser>, ApplicationUser, Task> change) {
        await using var scope = Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByIdAsync(id);
        var changing = change(users, user!);
        await changing;
        if (changing is Task<IdentityResult> answered) (await answered).Succeeded.Should().BeTrue();
    }

    /// <summary>What the check of the host names, asked in a scope of its own as the list asks it.</summary>
    public async Task<IReadOnlyCollection<ClaimsPrincipal>> EndedAsync(params ClaimsPrincipal[] principals) {
        await using var scope = Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IdentitySignInCheck<ApplicationUser>>().FindEndedAsync(principals, Ct);
    }

    /// <summary>The principal the API token scheme makes for a token of the person.</summary>
    public async Task<ClaimsPrincipal> SignInWithAppPasswordAsync(string id) {
        await using var scope = Services.CreateAsyncScope();
        var issued = await scope.ServiceProvider.GetRequiredService<IAppPasswords>()
            .CreateAsync(id, "Script", AppPasswordScope.Api("ledger.read"), Ct);
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Headers.Authorization = $"Bearer {issued.Value.Secret}";
        var answer = await scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Authentication.IAuthenticationService>()
            .AuthenticateAsync(context, ApiTokenAuthenticationDefaults.AuthenticationScheme);
        return answer.Principal!;
    }

    public async Task<HttpClient> SignInBrowserAsync(string id) {
        var browser = new HttpClient { BaseAddress = new Uri(address) };
        (await browser.GetAsync($"/sign-in/{id}", Ct)).EnsureSuccessStatusCode();
        return browser;
    }

    public async ValueTask DisposeAsync() {
        await app.StopAsync(CancellationToken.None);
        await app.DisposeAsync();
    }
}

public sealed class SignInDbContext(DbContextOptions<SignInDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.ApplyElarionIdentity<ApplicationUser, ApplicationRole, Guid>();
    }
}

/// <summary>Starts a disposable PostgreSQL container and creates Identity's tables and two roles once.</summary>
public sealed class IdentitySignInFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public string ConnectionString { get; private set; } = "";

    public async ValueTask InitializeAsync() {
        PostgreSqlContainer container;
        try {
            container = await TestContainerLifecycle.Shared.StartAsync(() => new PostgreSqlBuilder("postgres:17-alpine").Build());
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
            return;
        }

        _container = container;
        ConnectionString = container.GetConnectionString();
        await using (var context = new SignInDbContext(new DbContextOptionsBuilder<SignInDbContext>().UseNpgsql(ConnectionString).Options)) {
            await context.Database.EnsureCreatedAsync();
            foreach (var role in (string[])["editor", "reviewer"])
                context.Add(new ApplicationRole { Id = Guid.CreateVersion7(), Name = role, NormalizedName = role.ToUpperInvariant() });
            await context.SaveChangesAsync();
        }

        IsAvailable = true;
    }

    public async ValueTask DisposeAsync() {
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }
}
