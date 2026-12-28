using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Diagnostics;
using Elarion.Pipeline;
using Elarion.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Agents;

public sealed record ReadSecret : IQuery;

public sealed record Secret(string Reader);

internal sealed class ReadSecretHandler(ICurrentUser user) : IHandler<ReadSecret, Result<Secret>> {
    public ValueTask<Result<Secret>> HandleAsync(ReadSecret query, CancellationToken ct) {
        return ValueTask.FromResult<Result<Secret>>(new Secret(user.UserId));
    }
}

/// <summary>
/// Spec 0086, FR-025: an agent's tool call is checked against the permissions of the turn's user, whatever code runs the
/// turn: the tool call is a caller's call, and it goes through the operation's way in.
/// </summary>
public sealed class AgentToolCallerTests {
    private const string Permission = "notes.secret";

    [Fact]
    public async Task Spec0086_FR025_AToolCallForAUserWithoutThePermission_IsRefused() {
        await using var host = Host();
        var rita = User("rita");

        var session = await host.OpenAsync(rita);
        var run = await host.RunAsync(rita, session, "call notes_secret {}");

        run.Results.Single().Content.ToString().Should().Contain("forbidden");
    }

    [Fact]
    public async Task Spec0086_FR025_AToolCallForAUserWithThePermission_RunsAsThatUser() {
        await using var host = Host();
        var ed = User("ed", Permission);

        var session = await host.OpenAsync(ed);
        var run = await host.RunAsync(ed, session, "call notes_secret {}");

        var result = run.Results.Single().Content.ToString();
        result.Should().NotContain("forbidden").And.Contain("\"ed\"");
    }

    // Spec 0161, FR-021 and FR-022: a session that began before the operation was renamed still names the old tool.
    [Fact]
    public async Task Spec0161_AToolCallUnderAFormerName_RunsTheOperation_AndNoListShowsIt() {
        await using var host = Host("notes.hidden");
        var ed = User("ed", Permission);
        using var meter = new MeterCollector(HandlerTelemetry.MeterName);

        var session = await host.OpenAsync(ed);
        var run = await host.RunAsync(ed, session, "call notes_hidden {}");

        run.Results.Single().Content.ToString().Should().Contain("\"ed\"");
        host.Runtime.Turns.Single().Tools.Select(static tool => tool.Name).Should().Equal("notes_secret");
        meter.Measurements.Should().ContainSingle(static m => m.InstrumentName == "elarion.operation.former_name_calls"
                                                              && m.HasTag("elarion.operation.former_name", "notes.hidden"));
    }

    private static ClaimsPrincipal User(string id, params string[] permissions) {
        Claim[] claims = [new("sub", id), new(ClaimTypes.Role, "reader"), .. permissions.Select(static p => new Claim("permission", p))];
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    // The agents' host with one Notes operation that relies on its operation permission, wired as the generator wires
    // it: the handler without an authorization stage, since it has no resource rule, and the way in, whose authorization
    // stage checks who may call.
    private static AgentTestHost Host(params string[] formerNames) {
        return AgentTestHost.Create(services: services => {
            services.AddElarionAuthorization();
            services.AddElarionOperationAdmission();
            services.AddSingleton(new OperationDispatcher()
                .Map<ReadSecret, Secret>(Permission, client: new OperationClientMetadata { Module = "Notes" },
                    aliases: formerNames)
                .Freeze());
            services.AddScoped<IHandler<ReadSecret, Result<Secret>>>(static sp => Pipeline(sp, wayIn: false));
            services.AddScoped<IOperation<ReadSecret, Result<Secret>>>(static sp =>
                new Operation<ReadSecret, Result<Secret>>(Pipeline(sp, wayIn: true)));
        });
    }

    private static IHandler<ReadSecret, Result<Secret>> Pipeline(IServiceProvider sp, bool wayIn) {
        var handler = new ReadSecretHandler(sp.GetRequiredService<ICurrentUser>());
        return wayIn
            ? new AuthorizationDecorator<ReadSecret, Result<Secret>>(
                handler,
                new HandlerMetadata(typeof(ReadSecretHandler), typeof(ReadSecret), typeof(Result<Secret>)),
                sp.GetRequiredService<IAuthorizer>(),
                Permission)
            : handler;
    }
}
