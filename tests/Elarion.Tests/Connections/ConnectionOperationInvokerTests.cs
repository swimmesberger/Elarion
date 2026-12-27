using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Dispatch;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Connections;

public sealed class ConnectionOperationInvokerTests {
    private sealed record Request(string Value);

    private sealed record Response(
        string Value,
        ClaimsPrincipal Principal,
        ClientConnection Connection,
        CustomMetadata? Metadata);

    private sealed record StreamRequest;

    private sealed record CustomMetadata(string Value);

    private sealed record WrongRequest;

    private sealed record InferredRequest(string Value) : IQuery<InferredRequest, InferredResponse>;

    private sealed record InferredResponse(string Value, CustomMetadata? Metadata);

    private sealed record InferredStreamRequest : IStreamRequest<InferredStreamRequest, int>;

    [Fact]
    public async Task InvokeAsync_UsesDecoratedHandlerAndSeedsExactConnectionContext() {
        var principal = Principal("old-user");
        var snapshot = Connection("old", principal, 0);
        var sink = new CountingSink(snapshot);
        var calls = new CallLog();
        using var provider = CreateUnaryProvider(calls);
        var metadata = new CustomMetadata("adapter-value");

        var invoker = new ConnectionOperationInvoker(provider, sink);

        var result = await invoker.InvokeAsync<Request, Response>(
            new Request("hello"),
            context => context.Set(metadata),
            TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Value.Should().Be("hello");
        result.Value.Principal.Should().BeSameAs(principal);
        result.Value.Connection.Should().BeSameAs(snapshot);
        result.Value.Metadata.Should().BeSameAs(metadata);
        calls.Calls.Should().Equal("decorator", "handler");
        sink.ReadCount.Should().Be(1);
    }

    [Fact]
    public async Task InvokeAsync_EnrichmentCannotOverrideFrameworkIdentity() {
        var principal = Principal("framework-user");
        var snapshot = Connection("framework", principal, 3);
        var spoofedPrincipal = Principal("spoofed-user");
        var spoofedConnection = Connection("spoofed", spoofedPrincipal, 99);
        using var provider = CreateUnaryProvider(new CallLog());

        var result = await new ConnectionOperationInvoker(provider, new CountingSink(snapshot))
            .InvokeAsync<Request, Response>(
                new Request("protected"),
                context => {
                    context.Set<ClaimsPrincipal>(spoofedPrincipal);
                    context.Set<ClientConnection>(spoofedConnection);
                },
                TestContext.Current.CancellationToken);

        result.Value!.Principal.Should().BeSameAs(principal);
        result.Value.Connection.Should().BeSameAs(snapshot);
    }

    [Fact]
    public async Task InvokeAsync_CapturesConnectionOnceAndKeepsOldSnapshotDuringPromotionRace() {
        var oldSnapshot = Connection("old", Principal("old-user"), 0);
        var newSnapshot = Connection("new", Principal("new-user"), 1);
        var sink = new PromotingGetterSink(oldSnapshot, newSnapshot);
        using var provider = CreateUnaryProvider(new CallLog());

        var result = await new ConnectionOperationInvoker(provider, sink).InvokeAsync<Request, Response>(
            new Request("race"),
            context => sink.PromotionObservedDuringEnrichment = sink.ReadCount == 1,
            TestContext.Current.CancellationToken);

        sink.ReadCount.Should().Be(1);
        sink.PromotionObservedDuringEnrichment.Should().BeTrue();
        result.Value!.Principal.Should().BeSameAs(oldSnapshot.Principal);
        result.Value.Connection.Should().BeSameAs(oldSnapshot);
    }

    [Fact]
    public async Task InvokeAsync_NextInvocationObservesPromotedSnapshot() {
        var oldSnapshot = Connection("old", Principal("old-user"), 0);
        var newSnapshot = Connection("new", Principal("new-user"), 1);
        var sink = new MutableSink(oldSnapshot);
        using var provider = CreateUnaryProvider(new CallLog());

        var invoker = new ConnectionOperationInvoker(provider, sink);

        var first = await invoker.InvokeAsync<Request, Response>(
            new Request("first"), TestContext.Current.CancellationToken);
        sink.Current = newSnapshot;
        var second = await invoker.InvokeAsync<Request, Response>(
            new Request("second"), TestContext.Current.CancellationToken);

        first.Value!.Connection.Should().BeSameAs(oldSnapshot);
        second.Value!.Connection.Should().BeSameAs(newSnapshot);
        second.Value.Principal.Should().BeSameAs(newSnapshot.Principal);
        sink.ReadCount.Should().Be(2);
    }

    [Fact]
    public async Task InvokeAsync_FailedResultRemainsAValue() {
        var expected = AppError.Conflict("already handled");
        using var provider = new ServiceCollection()
            .AddScoped<IHandler<Request, Result<Response>>>(_ => new FailingHandler(expected))
            .AddWayIn<Request, Result<Response>>()
            .BuildServiceProvider();

        var result =
            await new ConnectionOperationInvoker(provider, new CountingSink(Connection("failure", Principal("user"))))
                .InvokeAsync<Request, Response>(new Request("fail"), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Be(expected);
    }

    [Fact]
    public async Task InvokeAsync_InfersBothTypeArgumentsFromSelfTypedMarker() {
        using var provider = new ServiceCollection()
            .AddScoped<ScopeValues>()
            .AddSingleton<IDispatchScopeInitializer, ScopeValuesInitializer>()
            .AddScoped<IHandler<InferredRequest, Result<InferredResponse>>, InferredHandler>()
            .AddWayIn<InferredRequest, Result<InferredResponse>>()
            .BuildServiceProvider();
        var invoker =
            new ConnectionOperationInvoker(provider, new CountingSink(Connection("inferred", Principal("user"))));

        var result = await invoker.InvokeAsync(
            new InferredRequest("inferred"), TestContext.Current.CancellationToken);
        var enriched = await invoker.InvokeAsync(
            new InferredRequest("enriched"),
            context => context.Set(new CustomMetadata("adapter")),
            TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Value.Should().Be("inferred");
        result.Value.Metadata.Should().BeNull();
        enriched.Value!.Metadata!.Value.Should().Be("adapter");
    }

    [Fact]
    public async Task InvokeStreamAsync_InfersItemTypeFromSelfTypedStreamMarker() {
        using var provider = new ServiceCollection()
            .AddScoped<IStreamHandler<InferredStreamRequest, int>, InferredStreamHandler>()
            .AddStreamWayIn<InferredStreamRequest, int>()
            .BuildServiceProvider();
        var invoker =
            new ConnectionOperationInvoker(provider, new CountingSink(Connection("inferred", Principal("user"))));

        var start = await invoker.InvokeStreamAsync(
            new InferredStreamRequest(), TestContext.Current.CancellationToken);

        start.IsSuccess.Should().BeTrue();
        var values = new List<int>();
        await foreach (var value in start.Value!)
            values.Add(value);
        values.Should().Equal(1, 2);
    }

    [Fact]
    public async Task InvokeNamedAsync_FiltersConnectionRoutesAndValidatesDecodedType() {
        var connectionCalls = 0;
        var jsonRpcCalls = 0;
        var dispatcher = new OperationDispatcher()
            .MapDelegate<Request, Response>(
                "connection.call",
                (request, services, _) => {
                    connectionCalls++;
                    var values = services.GetRequiredService<ScopeValues>();
                    return ValueTask.FromResult<Result<Response>>(
                        new Response(request.Value, values.Principal!, values.Connection!, values.Metadata));
                },
                OperationTransports.Connection)
            .MapDelegate<Request, Response>(
                "jsonrpc.only",
                (request, _, _) => {
                    jsonRpcCalls++;
                    return ValueTask.FromResult<Result<Response>>(
                        new Response(request.Value, new ClaimsPrincipal(), Connection("unused", new ClaimsPrincipal()),
                            null));
                },
                OperationTransports.Rpc)
            .Freeze();
        var snapshot = Connection("named", Principal("named-user"));
        var sink = new CountingSink(snapshot);
        using var provider = new ServiceCollection()
            .AddScoped<ScopeValues>()
            .AddSingleton<IDispatchScopeInitializer, ScopeValuesInitializer>()
            .BuildServiceProvider();

        var invoker = new ConnectionOperationInvoker(provider, sink);

        var success = await invoker.InvokeNamedAsync(
            dispatcher,
            "connection.call",
            new Request("ok"),
            context => context.Set(new CustomMetadata("named")),
            TestContext.Current.CancellationToken);
        var hidden = await invoker.InvokeNamedAsync(
            dispatcher, "jsonrpc.only", new Request("hidden"), TestContext.Current.CancellationToken);
        var unknown = await invoker.InvokeNamedAsync(
            dispatcher, "unknown", new Request("unknown"), TestContext.Current.CancellationToken);
        var wrongType = async () => await invoker.InvokeNamedAsync(
            dispatcher, "connection.call", new WrongRequest(), TestContext.Current.CancellationToken);

        success.IsSuccess.Should().BeTrue();
        success.Value.Should().BeOfType<Response>().Which.Connection.Should().BeSameAs(snapshot);
        connectionCalls.Should().Be(1);
        sink.ReadCount.Should().Be(3);
        hidden.IsSuccess.Should().BeFalse();
        unknown.IsSuccess.Should().BeFalse();
        hidden.Error.Kind.Should().Be(ErrorKind.NotFound);
        unknown.Error.Kind.Should().Be(ErrorKind.NotFound);
        hidden.Error.Message.Should().Be(unknown.Error.Message);
        jsonRpcCalls.Should().Be(0);
        await wrongType.Should().ThrowAsync<ArgumentException>().WithMessage("*decoded request*Request*WrongRequest*");
        connectionCalls.Should().Be(1);
        // Every named call — including the rejected decode — captured the snapshot exactly once.
        sink.ReadCount.Should().Be(4);
    }

    [Fact]
    public async Task InvokeStreamAsync_KeepsScopeAliveThroughLazyEnumerationAndDisposesAtTerminalState() {
        ScopeProbe? probe = null;
        var snapshot = Connection("stream", Principal("stream-user"));
        using var provider = new ServiceCollection()
            .AddScoped<ScopeValues>()
            .AddScoped<ScopeProbe>(_ => probe = new ScopeProbe())
            .AddSingleton<IDispatchScopeInitializer, ScopeValuesInitializer>()
            .AddScoped<IStreamHandler<StreamRequest, int>, ObservingStreamHandler>()
            .AddStreamWayIn<StreamRequest, int>()
            .BuildServiceProvider();

        var start = await new ConnectionOperationInvoker(provider, new CountingSink(snapshot))
            .InvokeStreamAsync<StreamRequest, int>(new StreamRequest(), TestContext.Current.CancellationToken);

        start.IsSuccess.Should().BeTrue();
        probe.Should().NotBeNull();
        probe!.Disposed.Should().BeFalse();
        var values = new List<int>();
        await foreach (var value in start.Value!)
            values.Add(value);

        values.Should().Equal(1, 2);
        probe.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task InvokeStreamAsync_StartupFailureDisposesScopeImmediately() {
        ScopeProbe? probe = null;
        using var provider = new ServiceCollection()
            .AddScoped<ScopeProbe>(_ => probe = new ScopeProbe())
            .AddScoped<IStreamHandler<StreamRequest, int>, RejectingStreamHandler>()
            .AddStreamWayIn<StreamRequest, int>()
            .BuildServiceProvider();

        var start = await new ConnectionOperationInvoker(provider,
                new CountingSink(Connection("rejected", Principal("user"))))
            .InvokeStreamAsync<StreamRequest, int>(new StreamRequest(), TestContext.Current.CancellationToken);

        start.IsSuccess.Should().BeFalse();
        start.Error.Kind.Should().Be(ErrorKind.NotFound);
        probe.Should().NotBeNull();
        probe!.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task InvokeAsync_FlowsCancellationTokenUnchanged() {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var observed = new CancellationCapture();
        using var provider = new ServiceCollection()
            .AddSingleton(observed)
            .AddScoped<IHandler<Request, Result<Response>>, CancellationObservingHandler>()
            .AddWayIn<Request, Result<Response>>()
            .BuildServiceProvider();

        var result =
            await new ConnectionOperationInvoker(provider, new CountingSink(Connection("cancel", Principal("user"))))
                .InvokeAsync<Request, Response>(new Request("cancel"), cancellation.Token);

        result.IsSuccess.Should().BeTrue();
        observed.Token.Should().Be(cancellation.Token);
        observed.Token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void InvokeAsync_EnrichmentFailurePropagatesBeforeDispatch() {
        var calls = new CallLog();
        var sink = new CountingSink(Connection("enrichment", Principal("user")));
        using var provider = CreateUnaryProvider(calls);

        var invoke = () => new ConnectionOperationInvoker(provider, sink).InvokeAsync<Request, Response>(
            new Request("ignored"),
            _ => throw new InvalidOperationException("enrichment failed"),
            TestContext.Current.CancellationToken);

        invoke.Should().Throw<InvalidOperationException>().WithMessage("enrichment failed");
        sink.ReadCount.Should().Be(1);
        calls.Calls.Should().BeEmpty();
    }

    private static ServiceProvider CreateUnaryProvider(CallLog calls) {
        return new ServiceCollection()
            .AddSingleton(calls)
            .AddScoped<ScopeValues>()
            .AddSingleton<IDispatchScopeInitializer, ScopeValuesInitializer>()
            .AddScoped<UnaryHandler>()
            .AddScoped<IHandler<Request, Result<Response>>>(services =>
                new RecordingDecorator(
                    services.GetRequiredService<UnaryHandler>(),
                    services.GetRequiredService<CallLog>()))
            .AddWayIn<Request, Result<Response>>()
            .BuildServiceProvider();
    }

    private static ClaimsPrincipal Principal(string subject) {
        return new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", subject)], "test"));
    }

    private static ClientConnection Connection(
        string id,
        ClaimsPrincipal principal,
        long revision = 0) {
        return new ClientConnection {
            ConnectionId = id,
            Transport = "test",
            Principal = principal,
            PrincipalId = principal.FindFirst("sub")?.Value,
            ConnectedAt = DateTimeOffset.UnixEpoch,
            IdentityRevision = revision
        };
    }

    private sealed class ScopeValues {
        public ClaimsPrincipal? Principal { get; set; }
        public ClientConnection? Connection { get; set; }
        public CustomMetadata? Metadata { get; set; }
    }

    private sealed class ScopeValuesInitializer : IDispatchScopeInitializer {
        public void Initialize(IServiceProvider callScope, DispatchScopeContext context) {
            var values = callScope.GetRequiredService<ScopeValues>();
            context.TryGet(out ClaimsPrincipal? principal).Should().BeTrue();
            context.TryGet(out ClientConnection? connection).Should().BeTrue();
            context.TryGet(out CustomMetadata? metadata);
            values.Principal = principal;
            values.Connection = connection;
            values.Metadata = metadata;
        }
    }

    private sealed class CallLog {
        public List<string> Calls { get; } = [];
    }

    private sealed class UnaryHandler(ScopeValues values, CallLog calls)
        : IHandler<Request, Result<Response>> {
        public ValueTask<Result<Response>> HandleAsync(Request request, CancellationToken ct) {
            calls.Calls.Add("handler");
            return ValueTask.FromResult<Result<Response>>(
                new Response(request.Value, values.Principal!, values.Connection!, values.Metadata));
        }
    }

    private sealed class RecordingDecorator(IHandler<Request, Result<Response>> inner, CallLog calls)
        : IHandler<Request, Result<Response>> {
        public ValueTask<Result<Response>> HandleAsync(Request request, CancellationToken ct) {
            calls.Calls.Add("decorator");
            return inner.HandleAsync(request, ct);
        }
    }

    private sealed class InferredHandler(ScopeValues values) : IHandler<InferredRequest, Result<InferredResponse>> {
        public ValueTask<Result<InferredResponse>> HandleAsync(InferredRequest request, CancellationToken ct) {
            return ValueTask.FromResult<Result<InferredResponse>>(new InferredResponse(request.Value, values.Metadata));
        }
    }

    private sealed class InferredStreamHandler : IStreamHandler<InferredStreamRequest, int> {
        public ValueTask<Result<IAsyncEnumerable<int>>>
            HandleAsync(InferredStreamRequest request, CancellationToken ct) {
            return ValueTask.FromResult(Result<IAsyncEnumerable<int>>.Success(Items()));
        }

        private static async IAsyncEnumerable<int> Items() {
            yield return 1;
            await Task.Yield();
            yield return 2;
        }
    }

    private sealed class FailingHandler(AppError error) : IHandler<Request, Result<Response>> {
        public ValueTask<Result<Response>> HandleAsync(Request request, CancellationToken ct) {
            return ValueTask.FromResult<Result<Response>>(error);
        }
    }

    private sealed class ScopeProbe : IDisposable {
        public bool Disposed { get; private set; }

        public void Dispose() {
            Disposed = true;
        }
    }

    private sealed class ObservingStreamHandler(ScopeProbe probe, ScopeValues values)
        : IStreamHandler<StreamRequest, int> {
        public ValueTask<Result<IAsyncEnumerable<int>>> HandleAsync(StreamRequest request, CancellationToken ct) {
            values.Connection.Should().NotBeNull();
            values.Principal.Should().BeSameAs(values.Connection!.Principal);
            return ValueTask.FromResult(Result<IAsyncEnumerable<int>>.Success(Values(probe)));
        }

        private static async IAsyncEnumerable<int> Values(ScopeProbe probe) {
            probe.Disposed.Should().BeFalse();
            yield return 1;
            await Task.Yield();
            probe.Disposed.Should().BeFalse();
            yield return 2;
        }
    }

    private sealed class RejectingStreamHandler(ScopeProbe probe) : IStreamHandler<StreamRequest, int> {
        public ValueTask<Result<IAsyncEnumerable<int>>> HandleAsync(StreamRequest request, CancellationToken ct) {
            probe.Disposed.Should().BeFalse();
            return ValueTask.FromResult<Result<IAsyncEnumerable<int>>>(AppError.NotFound("rejected"));
        }
    }

    private sealed class CancellationCapture {
        public CancellationToken Token { get; set; }
    }

    private sealed class CancellationObservingHandler(CancellationCapture capture)
        : IHandler<Request, Result<Response>> {
        public ValueTask<Result<Response>> HandleAsync(Request request, CancellationToken ct) {
            capture.Token = ct;
            var principal = new ClaimsPrincipal();
            return ValueTask.FromResult<Result<Response>>(
                new Response(request.Value, principal, Connection("unused", principal), null));
        }
    }

    private class CountingSink(ClientConnection connection) : IClientConnectionSink {
        public ValueTask CloseAsync(
            ClientConnectionCloseReason reason = ClientConnectionCloseReason.Requested, CancellationToken ct = default) {
            throw new NotSupportedException();
        }

        protected ClientConnection Snapshot = connection;
        private int _readCount;

        public DateTimeOffset LastHeardAt => default;

        public ClientConnectionState ConnectionState { get; } = new(connection);

        public virtual ClientConnection Connection {
            get {
                Interlocked.Increment(ref _readCount);
                return Snapshot;
            }
        }

        public int ReadCount => _readCount;

        public ValueTask SendAsync<TPayload>(string name, TPayload payload, CancellationToken ct = default)
            where TPayload : class {
            throw new NotSupportedException();
        }

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            string name,
            TRequest request,
            ClientInvokeOptions? options = null,
            CancellationToken ct = default)
            where TRequest : class {
            throw new NotSupportedException();
        }
    }

    private sealed class MutableSink(ClientConnection connection) : CountingSink(connection) {
        public ClientConnection Current {
            get => Snapshot;
            set => Snapshot = value;
        }
    }

    private sealed class PromotingGetterSink(ClientConnection oldSnapshot, ClientConnection newSnapshot)
        : CountingSink(oldSnapshot) {
        public bool PromotionObservedDuringEnrichment { get; set; }

        public override ClientConnection Connection {
            get {
                var captured = base.Connection;
                Snapshot = newSnapshot;
                return captured;
            }
        }
    }
}
