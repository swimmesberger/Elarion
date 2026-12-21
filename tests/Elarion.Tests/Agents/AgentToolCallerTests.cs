using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;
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
/// Spec 0086, FR-025: an agent's tool call is checked against the permissions of the turn's user while the operation
/// that runs the agent is being served, also when the turn runs inside an application call (as it will once a stream
/// operation opens one for the caller it admitted).
/// </summary>
public sealed class AgentToolCallerTests {
    private const string Permission = "notes.secret";

    [Fact]
    public async Task Spec0086_FR025_InsideAnApplicationCall_AToolCallForAUserWithoutThePermission_IsRefused() {
        await using var host = Host();
        var rita = User("rita");

        using (ApplicationCall.Begin()) {
            var session = await host.OpenAsync(rita);
            var run = await host.RunAsync(rita, session, "call notes_secret {}");

            run.Results.Single().Content.ToString().Should().Contain("forbidden");
            ApplicationCall.IsActive.Should().BeTrue("the code that ran the turn is the application again");
        }
    }

    [Fact]
    public async Task Spec0086_FR025_InsideAnApplicationCall_AToolCallForAUserWithThePermission_RunsAsThatUser() {
        await using var host = Host();
        var ed = User("ed", Permission);

        using (ApplicationCall.Begin()) {
            var session = await host.OpenAsync(ed);
            var run = await host.RunAsync(ed, session, "call notes_secret {}");

            var result = run.Results.Single().Content.ToString();
            result.Should().NotContain("forbidden").And.Contain("\"ed\"");
        }
    }

    private static ClaimsPrincipal User(string id, params string[] permissions) {
        Claim[] claims = [new("sub", id), new(ClaimTypes.Role, "reader"), .. permissions.Select(static p => new Claim("permission", p))];
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    // The agents' host with one Notes operation that relies on its operation permission, wired as the generator wires
    // it: the authorization decorator with the permission in front of the handler, and the way in, whose decorator checks
    // who may call.
    private static AgentTestHost Host() {
        return AgentTestHost.Create(services: services => {
            services.AddElarionAuthorization();
            services.AddSingleton(new OperationDispatcher()
                .Map<ReadSecret, Secret>(Permission, client: new OperationClientMetadata { Module = "Notes" })
                .Freeze());
            services.AddScoped<IHandler<ReadSecret, Result<Secret>>>(static sp => Pipeline(sp, wayIn: false));
            services.AddScoped<IOperation<ReadSecret, Result<Secret>>>(static sp =>
                new Operation<ReadSecret, Result<Secret>>(Pipeline(sp, wayIn: true)));
        });
    }

    private static IHandler<ReadSecret, Result<Secret>> Pipeline(IServiceProvider sp, bool wayIn) {
        return new AuthorizationDecorator<ReadSecret, Result<Secret>>(
            new ReadSecretHandler(sp.GetRequiredService<ICurrentUser>()),
            new HandlerMetadata(typeof(ReadSecretHandler), typeof(ReadSecret), typeof(Result<Secret>)),
            sp.GetRequiredService<IAuthorizer>(),
            Permission,
            checksCaller: wayIn);
    }
}
