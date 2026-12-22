using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Grpc;
using Elarion.Tests.Operations;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// Spec 0086, scenario "A transport is always a caller's entry" (FR-024): an operation that admitted its caller runs as
/// the application, and a transport it starts from its handler still checks the scope's user against the operation it
/// reaches. <see cref="Relay"/> is the admitted operation; its caller may call it and nothing else, so the transport it
/// starts towards <see cref="Target"/> (or <see cref="TargetStream"/>) is refused, and a caller who may call both is
/// served by both. The generated route, <c>ElarionHttpResults</c>, the Web Push endpoints and the session endpoint are
/// <c>ATransportIsACallersEntryOverHttpTests</c>'s.
/// </summary>
public sealed class ATransportIsACallersEntryTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Admitted to the relay, and to nothing it relays to.
    private static readonly ClaimsPrincipal RelayOnly = OperationEntryHost.User("rita", ["entry.relay"]);

    // Admitted to the relay and to what it relays to.
    private static readonly ClaimsPrincipal MayCallBoth = OperationEntryHost.User("ed",
        ["entry.relay", "entry.target", "entry.targetStream"]);

    public static TheoryData<string> Transports => [
        "dispatch by name",
        "operation invoker",
        "stream invoker",
        "connection invoker, a scope per message",
        "connection invoker, a scope per connection",
        "connection stream, a scope per message",
        "connection stream, a scope per connection",
        "connection dispatch by name",
        "gRPC invoker",
        "gRPC stream invoker",
        "operation gate"
    ];

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Spec0086_FR024_ATransportStartedByAnAdmittedOperation_RefusesTheScopesUser_WhoMayNotCallItsTarget(
        string transport) {
        await using var host = OperationEntryHost.Start((services, ct) => Through(transport, services, RelayOnly, ct));

        var relayed = await OperationInvoker.InvokeAsync<Relay.Command, string>(
            host.Services, new Relay.Command(), OperationEntryHost.Caller(RelayOnly), Ct);

        relayed.Value.Should().Be(nameof(ErrorKind.Forbidden), $"{transport} is a caller's entry");
        host.Runs.Ran.Should().Equal(nameof(Relay));
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Spec0086_FR024_ATransportStartedByAnAdmittedOperation_ServesTheScopesUser_WhoMayCallItsTarget(
        string transport) {
        await using var host = OperationEntryHost.Start((services, ct) => Through(transport, services, MayCallBoth, ct));

        var relayed = await OperationInvoker.InvokeAsync<Relay.Command, string>(
            host.Services, new Relay.Command(), OperationEntryHost.Caller(MayCallBoth), Ct);

        relayed.Value.Should().Be(transport switch {
            "operation gate" => "admitted",
            _ when transport.Contains("stream", StringComparison.Ordinal) => "streamed",
            _ => "target ran"
        });
        host.Runs.Ran.Should().HaveCount(transport == "operation gate" ? 1 : 2)
            .And.Contain(nameof(Relay));
    }

    // What the relay answers: the target's answer through the transport, or the kind of the error that refused it.
    private static async ValueTask<string> Through(string transport, IServiceProvider scope, ClaimsPrincipal user,
        CancellationToken ct) {
        // The invokers open their own dispatch scope from the services they are given, as a transport does.
        var root = scope;
        var dispatcher = new OperationDispatcher().Map<Target.Command, string>("entry.target").Freeze();
        try {
            return transport switch {
                "dispatch by name" => Answer(await dispatcher.DispatchAsync("entry.target", new Target.Command(), scope,
                    ct)),
                "operation invoker" => Answer(await OperationInvoker.InvokeAsync<Target.Command, string>(
                    root, new Target.Command(), OperationEntryHost.Caller(user), ct)),
                "stream invoker" => await Answer(await StreamOperationInvoker.InvokeAsync<TargetStream.Request, string>(
                    root, new TargetStream.Request(), OperationEntryHost.Caller(user), ct)),
                "connection invoker, a scope per message" => await ThroughConnection(
                    ConnectionDispatchScopeMode.PerMessage, root, user, invoker =>
                        invoker.InvokeAsync<Target.Command, string>(new Target.Command(), ct).AsTask(), ct),
                "connection invoker, a scope per connection" => await ThroughConnection(
                    ConnectionDispatchScopeMode.PerConnection, root, user, invoker =>
                        invoker.InvokeAsync<Target.Command, string>(new Target.Command(), ct).AsTask(), ct),
                "connection stream, a scope per message" => await ThroughConnectionStream(
                    ConnectionDispatchScopeMode.PerMessage, root, user, ct),
                "connection stream, a scope per connection" => await ThroughConnectionStream(
                    ConnectionDispatchScopeMode.PerConnection, root, user, ct),
                "connection dispatch by name" => await ThroughConnection(ConnectionDispatchScopeMode.PerMessage, root,
                    user, async invoker => {
                        var named = await invoker.InvokeNamedAsync(dispatcher, "entry.target", new Target.Command(), ct);
                        return named.IsSuccess ? Result<string>.Success((string)named.Value) : Result<string>.Failure(named.Error);
                    }, ct),
                "gRPC invoker" => await root.GetRequiredService<GrpcOperationInvoker>()
                    .InvokeUnaryAsync<Target.Command, string>(new Target.Command(), OperationEntryHost.GrpcCall(user, ct)),
                "gRPC stream invoker" => await Answer(Result<StreamOperationInvocation<string>>.Success(
                    await root.GetRequiredService<GrpcStreamOperationInvoker>()
                        .InvokeServerStreamingAsync<TargetStream.Request, string>(new TargetStream.Request(),
                            OperationEntryHost.GrpcCall(user, ct)))),
                "operation gate" => await OperationGates.EvaluateAsync<Target.Command>(scope, ct) is { } denial
                    ? denial.Kind.ToString()
                    : "admitted",
                _ => throw new ArgumentOutOfRangeException(nameof(transport), transport, null)
            };
        }
        catch (RpcException refused) when (refused.StatusCode == StatusCode.PermissionDenied) {
            return nameof(ErrorKind.Forbidden);
        }
    }

    private static async Task<string> ThroughConnection(ConnectionDispatchScopeMode mode, IServiceProvider root,
        ClaimsPrincipal user, Func<ConnectionOperationInvoker, Task<Result<string>>> call, CancellationToken ct) {
        await using var invoker = new ConnectionOperationInvoker(root, OperationEntryHost.Connection(user),
            new ConnectionOperationInvokerOptions { ScopeMode = mode });
        ct.ThrowIfCancellationRequested();
        return Answer(await call(invoker));
    }

    private static async Task<string> ThroughConnectionStream(ConnectionDispatchScopeMode mode, IServiceProvider root,
        ClaimsPrincipal user, CancellationToken ct) {
        await using var invoker = new ConnectionOperationInvoker(root, OperationEntryHost.Connection(user),
            new ConnectionOperationInvokerOptions { ScopeMode = mode });
        return await Answer(await invoker.InvokeStreamAsync<TargetStream.Request, string>(new TargetStream.Request(), ct));
    }

    private static string Answer(Result<string> result) {
        return result.IsSuccess ? result.Value : result.Error.Kind.ToString();
    }

    private static string Answer(Result<object> result) {
        return result.IsSuccess ? (string)result.Value : result.Error.Kind.ToString();
    }

    private static async Task<string> Answer(Result<StreamOperationInvocation<string>> started) {
        if (!started.IsSuccess)
            return started.Error.Kind.ToString();

        await using var invocation = started.Value;
        var items = new List<string>();
        await foreach (var item in invocation)
            items.Add(item);

        return string.Join(", ", items);
    }
}
