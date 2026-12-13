using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Elarion.Abstractions.Identity;
using Elarion.AspNetCore;
using Elarion.Hosting;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Testing.AspNetCore;
using Elarion.Testing.Sql;
using Elarion.Tests.Migrations;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.Testing;

/// <summary>
/// The web test fixture (spec 0055, FR-001 to FR-006): a host composed on a <see cref="WebApplicationBuilder"/>, served
/// in memory with every Elarion route mapped, here the routes a module's <c>MapEndpoints</c> hook maps; its clients call
/// as a given caller whatever authentication the host has, a client makes the next test scope start from a reset, and
/// the pipeline can be replaced. On SQLite, so it always runs.
/// </summary>
public sealed class ElarionWebTestFixtureTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ClaimsPrincipal Ada = new(new ClaimsIdentity(
        [new Claim("sub", "ada"), new Claim(ClaimTypes.NameIdentifier, "ada")], "Test"));

    [Fact]
    public async Task AClient_CallsTheModulesRoute_AsItsUser() {
        await using var host = await StartAsync();
        using var client = host.CreateClient(Ada);

        var response = await client.GetAsync("/notes/whoami", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Be("ada");
    }

    [Fact]
    public async Task AClientWithoutAUser_CallsAsAnonymous() {
        await using var host = await StartAsync();
        using var client = host.CreateClient();

        var response = await client.GetAsync("/notes/whoami", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AfterAClient_TheNextTestScope_StartsFromAReset() {
        await using var host = await StartAsync();
        using (var client = host.CreateClient(Ada)) {
            (await client.PostAsync("/notes?text=committed", null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await CountNotesAsync(host)).Should().Be(1, "the request committed");

        await using var scope = await host.BeginScopeAsync(cancellationToken: Ct);
        (await scope.GetRequiredService<ISqlSession>().QueryValueAsync<long>($"SELECT count(*) FROM notes", Ct))
            .Should().Be(0);
    }

    [Fact]
    public async Task AHostWithAuthenticationOfItsOwn_StillSeesTheClientsUser() {
        await using var host = await StartAsync(configure: static builder => builder.Services
            .AddAuthentication("Refusing")
            .AddScheme<AuthenticationSchemeOptions, RefusingHandler>("Refusing", null));
        using var client = host.CreateClient(Ada);

        var response = await client.GetAsync("/notes/whoami", Ct);

        (await response.Content.ReadAsStringAsync(Ct)).Should().Be("ada");
    }

    [Fact]
    public async Task APipelineTheSubclassSetsUp_IsTheHostsPipeline() {
        await using var host = await StartAsync(pipeline: static app => {
            app.Use(static (context, next) => {
                context.Response.Headers["X-Pipeline"] = "own";
                return next(context);
            });
            app.UseElarion();
            app.MapElarion();
        });
        using var client = host.CreateClient(Ada);

        var response = await client.GetAsync("/notes/whoami", Ct);

        response.Headers.GetValues("X-Pipeline").Should().Equal("own");
    }

    [Fact]
    public async Task ABuilderWithTheTestServer_GetsItOnce() {
        await using var host = await StartAsync(configure: static builder => builder.WebHost.UseTestServer());
        using var client = host.CreateClient(Ada);

        (await client.GetAsync("/notes/whoami", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Services.GetServices<IServer>().Should().ContainSingle();
    }

    [Fact]
    public async Task Dispose_StopsTheHost() {
        var host = await StartAsync();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();

        await host.DisposeAsync();

        lifetime.ApplicationStopped.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void AClientOfAFixtureNotInitialized_IsRefused() {
        var host = new WebHost();

        var act = () => host.CreateClient();

        act.Should().Throw<InvalidOperationException>().WithMessage("*not initialized*");
    }

    private static async Task<WebHost> StartAsync(Action<WebApplicationBuilder>? configure = null,
        Action<WebApplication>? pipeline = null) {
        var host = new WebHost(configure, pipeline);
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        return host;
    }

    // Counted on a connection of its own: a scope of the fixture would itself count as a test that commits.
    private static async Task<long> CountNotesAsync(WebHost host) {
        await using var connection = new SqliteConnection(host.Database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM notes";
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A module's endpoint hook, as the host's bootstrapper calls it inside <c>MapElarion</c>.</summary>
    private static class NotesModule {
        public static void MapEndpoints(IEndpointRouteBuilder endpoints) {
            endpoints.MapGet("/notes/whoami", static (ICurrentUser user) =>
                user.IsAuthenticated ? Results.Text(user.UserId) : Results.Unauthorized());
            endpoints.MapPost("/notes", static async (string text, ISqlSession session, CancellationToken ct) => {
                await session.ExecuteAsync($"INSERT INTO notes (note) VALUES ({text})", ct);
                return Results.Ok();
            });
        }
    }

    /// <summary>
    /// A host composed by hand as a generated <c>AddElarion</c> composes it: SQLite, ASP.NET's package defaults and the
    /// endpoint map that calls the module's hook.
    /// </summary>
    private sealed class WebHost(Action<WebApplicationBuilder>? configure = null, Action<WebApplication>? pipeline = null)
        : ElarionWebTestFixture(SqliteTestServer.Default) {
        protected override string DatabasePool => nameof(ElarionWebTestFixtureTests);

        protected override WebApplicationBuilder CreateBuilder(ElarionTestDatabase database) {
            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
            builder.Services.AddRouting();
            builder.Services.AddLogging();
            builder.Services.AddElarionMigrations(options => {
                options.ApplyOnStartup = false;
                options.AddCodeMigrations(new DelegateCodeMigration("1", "create the notes",
                    static (context, ct) => context.ExecuteSqlAsync(
                        "CREATE TABLE notes (id INTEGER PRIMARY KEY AUTOINCREMENT, note TEXT NOT NULL)", ct)));
            });
            configure?.Invoke(builder);
            ElarionComposition.Compose(builder,
                elarion => elarion.UseSqlite(database.ConnectionString).UseCurrentUser(static user => user.UserIdClaimType = "sub"),
                static elarion => {
                    AspNetCorePackageDefaults.Register(elarion);
                    elarion.Services.AddSingleton(new ElarionEndpointMap(static (endpoints, _) => {
                        var group = endpoints.MapGroup(string.Empty);
                        NotesModule.MapEndpoints(group);
                        return group;
                    }));
                },
                static (services, validate) => services.BuildServiceProvider(
                    new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
            return builder;
        }

        protected override void ConfigurePipeline(WebApplication app) {
            if (pipeline is null)
                base.ConfigurePipeline(app);
            else
                pipeline(app);
        }
    }

    /// <summary>The host's own scheme: it never authenticates a request of the test's clients.</summary>
    private sealed class RefusingHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder) {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            return Task.FromResult(AuthenticateResult.Fail("no credentials of this scheme"));
        }
    }
}
