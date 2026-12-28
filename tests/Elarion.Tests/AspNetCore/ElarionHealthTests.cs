using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Hosting;
using Elarion.AspNetCore;
using Elarion.Hosting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// Spec 0116: the host's health over a real Kestrel host, and the command <c>health</c> that asks it.
/// <c>ElarionHostProcessTests</c> runs both as processes against PostgreSQL.
/// </summary>
public sealed class ElarionHealthTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheHealth_FollowsTheDatabase_AndSaysNothingElse() {
        var probe = new Probe();
        await using var app = await StartAsync(probe);

        (await AskAsync(app)).Should().Be((HttpStatusCode.OK, "Healthy"));
        probe.Answer = new DatabaseProbeResult { HasAnswered = false, Reason = "secret host is down" };
        (await AskAsync(app)).Should().Be((HttpStatusCode.ServiceUnavailable, "Unhealthy"));
        probe.Answer = DatabaseProbeResult.Answered;
        (await AskAsync(app)).Should().Be((HttpStatusCode.OK, "Healthy"));
        probe.Patience.Should().Be(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task TheHealth_CountsTheApplicationsOwnChecks() {
        await using var app = await StartAsync(new Probe(), static services =>
            services.AddHealthChecks().AddCheck("disk", static () => HealthCheckResult.Unhealthy("full")));

        (await AskAsync(app)).Should().Be((HttpStatusCode.ServiceUnavailable, "Unhealthy"));
    }

    [Fact]
    public async Task WithoutADatabase_TheHealthIsThatTheHostAnswers() {
        await using var app = await StartAsync(null);

        (await AskAsync(app)).Should().Be((HttpStatusCode.OK, "Healthy"));
    }

    [Fact]
    public async Task EveryoneMayAsk_InAHostThatRequiresSignIn() {
        await using var app = await StartAsync(new Probe(), static services => {
            services.AddAuthentication();
            services.AddAuthorizationBuilder().SetFallbackPolicy(
                new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        }, static app => app.UseAuthorization());

        (await AskAsync(app)).Should().Be((HttpStatusCode.OK, "Healthy"));
    }

    // The endpoint the page on coordination shows for an ingress: a node without the role is healthy all the same.
    [Fact]
    public async Task Spec0157_FR032_AnEndpointAnswersForARole_AndTheHealthDoesNotAskIt() {
        var lease = new Lease();
        await using var app = await StartAsync(new Probe(),
            services => services.AddKeyedSingleton<IRoleLease>("market-feed", lease),
            static app => app.MapGet("/roles/market-feed", ([FromKeyedServices("market-feed")] IRoleLease lease) =>
                lease.IsHeld ? Results.Ok() : Results.StatusCode(StatusCodes.Status503ServiceUnavailable)).AllowAnonymous());

        (await AskAsync(app, "/roles/market-feed")).Status.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await AskAsync(app)).Should().Be((HttpStatusCode.OK, "Healthy"));
        lease.IsHeld = true;
        (await AskAsync(app, "/roles/market-feed")).Status.Should().Be(HttpStatusCode.OK);
        (await AskAsync(app)).Should().Be((HttpStatusCode.OK, "Healthy"));
    }

    [Fact]
    public async Task OnlyAHostThatMapsIt_AnswersForItsHealth() {
        await using var app = await StartAsync(new Probe(), map: false);

        (await AskAsync(app)).Status.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task WithoutTheComposition_MappingItSaysWhatIsMissing() {
        await using var app = WebApplication.CreateSlimBuilder().Build();

        var act = () => app.MapElarionHealth();

        act.Should().Throw<InvalidOperationException>().WithMessage("*builder.AddElarion()*");
    }

    [Fact]
    public async Task TheCommand_EndsWithZero_OnlyForAHealthyServer() {
        var probe = new Probe();
        await using var app = await StartAsync(probe);
        var address = Address(app);

        (await RunAsync(new() { ["urls"] = address })).Should().Be((0, "Healthy", ""));
        probe.Answer = new DatabaseProbeResult { HasAnswered = false };
        (await RunAsync(new() { ["urls"] = address })).Should().Be((1, "Unhealthy", ""));
    }

    [Fact]
    public async Task TheCommand_EndsWithOne_WhenNoServerAnswers_AndSaysWhy() {
        var (exitCode, output, error) = await RunAsync(new() { ["urls"] = "http://127.0.0.1:1" });

        exitCode.Should().Be(1);
        output.Should().BeEmpty();
        error.Should().StartWith("No answer from http://127.0.0.1:1/healthz: ");
    }

    [Fact]
    public async Task TheCommand_WaitsFiveSecondsAtMost_ForAServerThatHangs() {
        using var hanging = new TcpListener(IPAddress.Loopback, 0);
        hanging.Start();
        var address = $"http://127.0.0.1:{((IPEndPoint)hanging.LocalEndpoint).Port}";

        var (exitCode, _, error) = await RunAsync(new() { ["urls"] = address }).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        exitCode.Should().Be(1);
        error.Should().StartWith("No answer from");
    }

    [Fact]
    public async Task TheCommand_TakesAWholeAddress_InPlaceOfTheSettings() {
        await using var app = await StartAsync(new Probe());
        var address = $"{Address(app)}/healthz";
        Dictionary<string, string?> elsewhere = new() { ["urls"] = "http://127.0.0.1:1" };

        (await RunAsync(elsewhere, "--address", address)).ExitCode.Should().Be(0);
        (await RunAsync(elsewhere, $"--address={address}")).ExitCode.Should().Be(0);
        (await RunAsync(elsewhere, "--address")).ExitCode.Should().Be(2);
        (await RunAsync(elsewhere, "--address", "/healthz")).ExitCode.Should().Be(2);
    }

    [Fact]
    public async Task TheCommand_IsNotFooledByAnAnswerThatIsNoHealth() {
        await using var app = await StartAsync(new Probe(), map: false);

        var (exitCode, _, error) = await RunAsync(new() { ["urls"] = Address(app) });

        exitCode.Should().Be(1);
        error.Should().Contain("answers 404").And.Contain("app.MapElarionHealth()");
    }

    [Theory]
    [InlineData("app.example.com")]
    [InlineData("*.example.com;other.example.org")]
    [InlineData("*")]
    public async Task TheCommand_SendsAHostNameTheServerAccepts(string allowedHosts) {
        await using var app = await StartAsync(new Probe(), settings: new() { ["AllowedHosts"] = allowedHosts },
            before: static app => app.UseHostFiltering());

        (await RunAsync(new() { ["urls"] = Address(app), ["AllowedHosts"] = allowedHosts })).ExitCode.Should().Be(0);
        if (allowedHosts != "*") (await AskAsync(app)).Status.Should().Be(HttpStatusCode.BadRequest, "the server does filter");
    }

    [Theory]
    [InlineData("http://localhost:5000/")]
    [InlineData("http://127.0.0.1:8080/", "urls=http://+:8080")]
    [InlineData("http://127.0.0.1:8080/", "urls=http://*:8080;https://*:8443")]
    [InlineData("http://127.0.0.1:8080/", "urls=https://[::]:8443;http://[::]:8080")]
    [InlineData("https://127.0.0.1:8443/", "urls=https://0.0.0.0:8443")]
    [InlineData("http://[::1]:8080/", "urls=http://[::1]:8080")]
    [InlineData("http://10.0.0.7:8080/", "urls=http://10.0.0.7:8080")]
    [InlineData("http://localhost:8080/", "urls=http://localhost:8080")]
    [InlineData("http://127.0.0.1:8080/", "http_ports=8080")]
    [InlineData("http://127.0.0.1:8081/", "http_ports=8081;8082", "https_ports=8443")]
    [InlineData("https://127.0.0.1:8443/", "https_ports=8443")]
    [InlineData("http://127.0.0.1:9000/", "urls=http://*:9000", "http_ports=8080")]
    [InlineData("http://127.0.0.1:7000/", "Kestrel:Endpoints:Http:Url=http://*:7000", "urls=http://*:9000")]
    [InlineData(null, "urls=http://unix:/run/app.sock")]
    [InlineData(null, "urls=http://127.0.0.1:0")]
    public void TheCommand_AsksWhereTheSettingsLetTheServerListen(string? expected, params string[] settings) {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings.Select(static setting =>
            new KeyValuePair<string, string?>(setting[..setting.IndexOf('=')], setting[(setting.IndexOf('=') + 1)..]))).Build();

        HealthCommand.ServerAddress(configuration)?.AbsoluteUri.Should().Be(expected);
        (HealthCommand.ServerAddress(configuration) is null).Should().Be(expected is null);
    }

    [Fact]
    public async Task WithoutAPortToAsk_TheCommandAsksForTheAddress() {
        var (exitCode, _, error) = await RunAsync(new() { ["urls"] = "http://unix:/run/app.sock" });

        exitCode.Should().Be(2);
        error.Should().Contain("--address");
    }

    private static async Task<WebApplication> StartAsync(IDatabaseProbe? probe, Action<IServiceCollection>? services = null,
        Action<WebApplication>? before = null, bool map = true, Dictionary<string, string?>? settings = null) {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(settings);
        if (probe is not null) builder.Services.AddSingleton(probe);
        services?.Invoke(builder.Services);
        builder.Services.AddHostFiltering(options =>
            options.AllowedHosts = builder.Configuration["AllowedHosts"]?.Split(';') ?? ["*"]);
        ElarionComposition.Compose(builder, static elarion => elarion.UseInMemory(), AspNetCorePackageDefaults.Register,
            static (collection, validate) => collection.BuildServiceProvider(validate));
        var app = builder.Build();
        before?.Invoke(app);
        if (map) app.MapElarionHealth();
        await app.StartAsync(Ct);
        return app;
    }

    private static string Address(WebApplication app) {
        return app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    }

    private static async Task<(HttpStatusCode Status, string Text)> AskAsync(WebApplication app, string path = "/healthz") {
        using var client = new HttpClient();
        using var answer = await client.GetAsync($"{Address(app)}{path}", Ct);
        return (answer.StatusCode, await answer.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(
        Dictionary<string, string?> settings, params string[] arguments) {
        var output = new StringWriter();
        var error = new StringWriter();
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Configuration.AddInMemoryCollection(settings);
        var exitCode = await HealthCommand.Instance.RunAsync(new ElarionCommandContext {
            Services = builder.Services, Configuration = builder.Configuration, Environment = builder.Environment,
            Arguments = ["health", .. arguments], Output = output, Error = error
        }, Ct);
        return (exitCode, output.ToString().Trim(), error.ToString().Trim());
    }

    private sealed class Lease : IRoleLease {
        public string Role => "market-feed";

        public bool IsHeld { get; set; }

        public CancellationToken HoldEnded => new(!IsHeld);

        public string? CurrentHolder => null;
    }

    private sealed class Probe : IDatabaseProbe {
        public DatabaseProbeResult Answer { get; set; } = DatabaseProbeResult.Answered;

        public TimeSpan Patience { get; private set; }

        public Task<DatabaseProbeResult> ProbeAsync(TimeSpan timeout, CancellationToken cancellationToken) {
            Patience = timeout;
            return Task.FromResult(Answer);
        }
    }
}
