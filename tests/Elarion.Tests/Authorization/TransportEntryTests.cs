using System.Runtime.CompilerServices;
using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Pipeline;
using Elarion.Identity;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// Spec 0086, FR-021 and FR-024, as spec 0088, FR-006 and FR-010, keeps them: a transport is always a caller's entry.
/// The dispatch by name, the operation gate and the framework's calls by type resolve the way in, which checks who may
/// call (the operation permission and the permission ceiling) on every call, whatever code started them; the handler's
/// pipeline, which the application resolves, has no such check.
/// </summary>
public sealed class TransportEntryTests {
    private const string Permission = "probe.run";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed record Probe;

    public sealed record ProbeStream;

    /// <summary>Answers that it ran.</summary>
    public sealed class ProbeHandler : IHandler<Probe, Result<bool>> {
        public ValueTask<Result<bool>> HandleAsync(Probe request, CancellationToken ct) {
            return ValueTask.FromResult<Result<bool>>(true);
        }
    }

    /// <summary>Yields three steps, each after it suspended.</summary>
    public sealed class ProbeStreamHandler : IStreamHandler<ProbeStream, bool> {
        public ValueTask<Result<IAsyncEnumerable<bool>>> HandleAsync(ProbeStream request, CancellationToken ct) {
            return ValueTask.FromResult(Result<IAsyncEnumerable<bool>>.Success(Steps(ct)));
        }

        private static async IAsyncEnumerable<bool> Steps([EnumeratorCancellation] CancellationToken ct) {
            for (var step = 0; step < 3; step++) {
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                yield return true;
            }
        }
    }

    public static TheoryData<string, string> Refused => new() {
        { "anonymous", nameof(ErrorKind.Unauthorized) },
        { "without the permission", nameof(ErrorKind.Forbidden) },
        { "with the permission beyond its ceiling", nameof(ErrorKind.Forbidden) }
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Spec0088_FR006_ADispatchByName_ChecksTheCaller(string caller, string kind) {
        await using var provider = Services();
        var dispatcher = Dispatcher();
        await using var scope = provider.CreateDispatchScope(Context(caller));

        var refused = await dispatcher.DispatchAsync(Permission, new Probe(), scope.ServiceProvider, Ct);

        refused.Error!.Kind.ToString().Should().Be(kind);
    }

    [Fact]
    public async Task Spec0086_FR021_ADispatchByName_RefusesACallerWithoutThePermission_AndServesOneWithIt() {
        await using var provider = Services();
        var dispatcher = Dispatcher();
        await using var refusedScope = provider.CreateDispatchScope(Context("without the permission"));
        await using var admittedScope = provider.CreateDispatchScope(Context("with the permission"));

        var refused = await dispatcher.DispatchAsync(Permission, new Probe(), refusedScope.ServiceProvider, Ct);
        var admitted = await dispatcher.DispatchAsync(Permission, new Probe(), admittedScope.ServiceProvider, Ct);

        refused.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        admitted.Value.Should().Be(true);
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Spec0088_FR014_TheOperationGate_ChecksTheCaller(string caller, string kind) {
        await using var provider = Services();
        await using var scope = provider.CreateDispatchScope(Context(caller));

        var refused = await OperationGates.EvaluateAsync<Probe>(scope.ServiceProvider, Ct);

        refused!.Kind.ToString().Should().Be(kind);
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Spec0088_FR010_TheOperationInvoker_ChecksTheCaller(string caller, string kind) {
        await using var provider = Services();

        var refused = await OperationInvoker.InvokeAsync<Probe, bool>(provider, new Probe(), Context(caller), Ct);

        refused.Error!.Kind.ToString().Should().Be(kind);
    }

    [Fact]
    public async Task Spec0086_FR021_TheOperationInvoker_RefusesACallerWithoutThePermission_AndServesOneWithIt() {
        await using var provider = Services();

        var refused = await OperationInvoker.InvokeAsync<Probe, bool>(
            provider, new Probe(), Context("without the permission"), Ct);
        var admitted = await OperationInvoker.InvokeAsync<Probe, bool>(
            provider, new Probe(), Context("with the permission"), Ct);

        refused.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        admitted.Value.Should().Be(true);
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Spec0088_FR010_TheStreamInvoker_ChecksTheCaller(string caller, string kind) {
        await using var provider = Services();

        var refused = await StreamOperationInvoker.InvokeAsync<ProbeStream, bool>(
            provider, new ProbeStream(), Context(caller), Ct);

        refused.Error!.Kind.ToString().Should().Be(kind);
    }

    [Fact]
    public async Task Spec0088_FR010_AStreamOfAnAdmittedCaller_ServesEveryStep() {
        await using var provider = Services();

        var started = await StreamOperationInvoker.InvokeAsync<ProbeStream, bool>(
            provider, new ProbeStream(), Context("with the permission"), Ct);
        await using var invocation = started.Value!;

        var steps = new List<bool>();
        await foreach (var step in invocation.WithCancellation(Ct))
            steps.Add(step);

        steps.Should().Equal(true, true, true);
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Spec0088_FR010_TheConnectionInvoker_WithItsReusedScope_ChecksTheCaller(string caller, string kind) {
        await using var provider = Services();
        await using var invoker = new ConnectionOperationInvoker(provider, new Sink(Principal(caller)),
            new ConnectionOperationInvokerOptions { ScopeMode = ConnectionDispatchScopeMode.PerConnection });

        var refused = await invoker.InvokeAsync<Probe, bool>(new Probe(), Ct);

        refused.Error!.Kind.ToString().Should().Be(kind);
    }

    [Fact]
    public async Task Spec0088_FR007_TheHandler_ResolvedByTheApplication_IsNotAskedWhoMayCall() {
        await using var provider = Services();
        await using var scope = provider.CreateDispatchScope(Context("anonymous"));

        var ran = await scope.ServiceProvider.GetRequiredService<IHandler<Probe, Result<bool>>>()
            .HandleAsync(new Probe(), Ct);

        ran.Value.Should().BeTrue("the application resolves the handler, and the application is no caller");
    }

    private static OperationDispatcher Dispatcher() {
        return new OperationDispatcher().Map<Probe, bool>(Permission).Freeze();
    }

    // The pipeline the generator emits for an operation that relies on its operation permission: the handler without an
    // authorization stage, since it has no resource rule, and the gate keyed by the request type; and its way in, the
    // pipeline built a second time with the authorization stage that checks who may call (spec 0088), which every
    // transport resolves.
    private static ServiceProvider Services() {
        var services = new ServiceCollection()
            .AddLogging()
            .AddElarionClaimsCurrentUser()
            .AddElarionAuthorization();
        services.AddScoped<IHandler<Probe, Result<bool>>>(static _ => new ProbeHandler());
        services.AddScoped<IOperation<Probe, Result<bool>>>(static sp => new Operation<Probe, Result<bool>>(
            new AuthorizationDecorator<Probe, Result<bool>>(
                new ProbeHandler(),
                new HandlerMetadata(typeof(ProbeHandler), typeof(Probe), typeof(Result<bool>)),
                sp.GetRequiredService<IAuthorizer>(),
                Permission)));
        services.AddKeyedSingleton<IOperationGate>(typeof(Probe),
            new AuthorizationGate(new HandlerMetadata(typeof(ProbeHandler), typeof(Probe), typeof(Result<bool>)),
                Permission));
        services.AddScoped<IStreamHandler<ProbeStream, bool>>(static _ => new ProbeStreamHandler());
        services.AddScoped<IStreamOperation<ProbeStream, bool>>(static sp =>
            new StreamOperation<ProbeStream, bool>(new StreamAuthorizationDecorator<ProbeStream, bool>(
                new ProbeStreamHandler(),
                new StreamHandlerMetadata(typeof(ProbeStreamHandler), typeof(ProbeStream), typeof(bool)),
                sp.GetRequiredService<IAuthorizer>(),
                Permission)));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static DispatchScopeContext Context(string caller) {
        var context = new DispatchScopeContext();
        context.Set(Principal(caller));
        return context;
    }

    private static ClaimsPrincipal Principal(string caller) {
        Claim[] claims = caller switch {
            "anonymous" => [],
            "without the permission" => [new Claim("sub", "rita"), new Claim("permission", "probe.read")],
            "with the permission" => [new Claim("sub", "ed"), new Claim("permission", Permission)],
            "with the permission beyond its ceiling" => [
                new Claim("sub", "token"), new Claim("permission", Permission),
                new Claim(PermissionCeiling.ClaimType, "probe.read")
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(caller), caller, null)
        };
        return caller == "anonymous"
            ? new ClaimsPrincipal(new ClaimsIdentity())
            : new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private sealed class Sink(ClaimsPrincipal principal) : IClientConnectionSink {
        public ValueTask CloseAsync(
            ClientConnectionCloseReason reason = ClientConnectionCloseReason.Requested, CancellationToken ct = default) {
            throw new NotSupportedException();
        }

        public DateTimeOffset LastHeardAt => default;

        public ClientConnectionState ConnectionState { get; } = new(new ClientConnection {
            ConnectionId = "c1",
            Transport = "test",
            Principal = principal,
            PrincipalId = principal.FindFirst("sub")?.Value,
            ConnectedAt = DateTimeOffset.UnixEpoch
        });

        public ValueTask SendAsync<TPayload>(string name, TPayload payload, CancellationToken ct = default)
            where TPayload : class {
            throw new NotSupportedException();
        }

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            string name, TRequest request, ClientInvokeOptions? options = null, CancellationToken ct = default)
            where TRequest : class {
            throw new NotSupportedException();
        }
    }
}
