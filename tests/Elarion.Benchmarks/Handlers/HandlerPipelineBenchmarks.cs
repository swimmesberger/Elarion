using System.Diagnostics;
using BenchmarkDotNet.Attributes;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Diagnostics;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Authorization;
using Elarion.Diagnostics;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Benchmarks.Handlers;

/// <summary>
/// Baseline numbers for the default handler dispatch pipeline — the hot path every request takes —
/// gating the "near-zero-cost abstractions" claim. The chains are wired by hand the way the registration generator
/// builds them (concrete handler + a scoped decorator factory, or a cached chain), so they measure the real runtime
/// decorator types without the module-bootstrapper machinery — the ActorCallBenchmarks philosophy.
///
/// The generator emits one stage in the authorization slot of every handler (ADR-0245, <c>AppendAuthorizationDecorator</c>):
/// <see cref="ApplicationCallDecorator{TRequest,TResponse}"/> for an operation that admits its caller without a check of
/// its own, <see cref="AuthorizationDecorator{TRequest,TResponse}"/> for every other operation, and
/// <see cref="ApplicationCallGuardDecorator{TRequest,TResponse}"/> for a handler that is no operation. The chain of
/// <c>Decorated</c>, <c>ScopeAndBareHandler</c>, <c>ResolveScopedAndCall</c>, <c>ResolveScopedWithHostWideDecorator</c>
/// and <c>ViaHandlerSender</c> has none of them: the host contributor's three slots, then the always-on
/// <see cref="ObservabilityDecorator{TRequest,TResponse}"/> (merged tracing + context enrichment, ADR-0059), outermost.
/// It is the generated chain minus that stage, kept as it was so earlier results stay comparable, and it is the base the
/// arms with the stage compare against.
///
/// The matrix (each arm runs with and without an OTel listener on the <c>Elarion.Handlers</c> source,
/// via <see cref="TracingListener"/> — the whole point of tracing being "free when nothing listens"):
/// <list type="bullet">
/// <item><c>DirectCall</c> — the bare handler's <c>HandleAsync</c> (no DI, no decorators): the floor.</item>
/// <item><c>Decorated</c> — a cached chain without the authorization-slot stage: the per-call cost of the always-on
/// observability decorator, and the base of the three arms below.</item>
/// <item><c>AnonymousOperation</c> — the cached chain the generator builds for an operation that admits its caller
/// without a check (<c>[AllowAnonymous]</c>): <c>Decorated</c> plus <see cref="ApplicationCallDecorator{TRequest,TResponse}"/>,
/// which begins an application call around the handler (an <c>AsyncLocal</c> write and its restore).</item>
/// <item><c>AuthorizedOperation</c> — the cached chain of an operation with authorization whose caller is admitted:
/// <c>Decorated</c> plus <see cref="AuthorizationDecorator{TRequest,TResponse}"/> over the real
/// <see cref="ClaimsAuthorizer"/>, deciding the implicit requirement (ADR-0141: authenticated, holding the permission
/// named like the operation, granted to every authenticated caller), then beginning the application call.</item>
/// <item><c>SentHandlerThatIsNoOperation</c> — the cached chain of a handler that is no operation, called inside an
/// application call as when an operation sends it: <c>Decorated</c> plus
/// <see cref="ApplicationCallGuardDecorator{TRequest,TResponse}"/>, which reads the mark. The application call is begun
/// once in its global setup, so the arm measures the send, not the begin.</item>
/// <item><c>DecoratedWithAsyncPassThrough</c> — <c>Decorated</c> plus an <c>async</c> pass-through decorator shaped like
/// <see cref="ApplicationCallDecorator{TRequest,TResponse}"/> without the mark: <c>AnonymousOperation</c> minus this arm
/// is the cost of beginning and ending the application call alone.</item>
/// <item><c>ScopeAndBareHandler</c> — a fresh scope + resolve the bare concrete handler + call: the DI
/// scope + scoped-instance cost a minimal API pays for <em>any</em> handler, decorators or not.</item>
/// <item><c>ResolveScopedAndCall</c> — a fresh DI scope, resolve <c>IHandler&lt;,&gt;</c> (builds a fresh chain), call: the
/// per-request cost of the chain without the authorization-slot stage. The chain is built as the generator builds it for
/// a handler outside the host's assembly, so it includes the ask for the host's pipeline contributor (ADR-0146), which
/// finds none.</item>
/// <item><c>ResolveScopedWithHostWideDecorator</c> — the same in a host whose contributor attaches one pass-through
/// host-wide decorator in the <c>Outer</c> slot: the per-request cost of a host-wide decorator.</item>
/// <item><c>ViaHandlerSender</c> — the same through the typed <see cref="IHandlerSender"/> mediator.</item>
/// <item><c>AuthorizedOperationThroughTheWayIn</c> — <c>AuthorizedOperation</c> as a transport reaches it (ADR-0246): the
/// same cached chain, its authorization stage told to check who may call on every call, behind the
/// <see cref="Operation{TRequest,TResponse}"/> adapter that is the way in. The difference to <c>AuthorizedOperation</c> is
/// the adapter's call.</item>
/// <item><c>ResolveWayInScopedAndCall</c> / <c>ViaOperationSender</c> — <c>ResolveScopedAndCall</c> and
/// <c>ViaHandlerSender</c> through the way in: <see cref="IOperation{TRequest,TResponse}"/> resolved from a fresh scope
/// (the chain built again behind the adapter, one object more per resolution), directly and through
/// <see cref="IOperationSender"/>.</item>
/// <item><c>SuspendingDirectCall</c> / <c>SuspendingDecorated</c> — a handler that really suspends (a plain
/// <c>async</c> method awaiting <c>Task.Yield()</c>, standing in for the database call of a typical handler), bare and
/// behind the observability decorator. The other arms complete synchronously; these show what a suspension costs,
/// which is where compiler state machines (pooled in the decorator) and runtime async differ most (ADR-0092). Their
/// time includes a thread-pool hop.</item>
/// </list>
/// The per-request allocation splits cleanly:
/// <c>ResolveScopedAndCall − ScopeAndBareHandler</c> is the cost Elarion adds over a bare handler for the chain without
/// the authorization-slot stage (the always-on decorator object rebuilt per resolution); a generated chain adds the
/// stage's object on top. The rest — <see cref="System.IServiceProvider"/> scope creation and the scoped handler
/// instance — is paid by the framework's request scope regardless of Elarion.
///
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*HandlerPipeline*"
///
/// Read the ABSOLUTE numbers, not the ratios: the baseline is a near-no-op awaited call (~4 ns), so
/// the ratio column is large by construction. <c>Decorated</c> with no listener allocates <b>zero bytes</b> and adds
/// only tens of nanoseconds; whether a generated chain does too is what the three arms with the authorization-slot stage
/// show. Tracing is free until observed: attaching a listener makes the decorated chain allocate an <c>Activity</c> per
/// call.
/// </summary>
[MemoryDiagnoser]
public class HandlerPipelineBenchmarks {
    [Params(false, true)] public bool TracingListener { get; set; }

    private ServiceProvider _provider = null!;
    private ServiceProvider _hostProvider = null!;
    private IServiceScope _scope = null!;
    private EchoHandler _direct = null!;
    private IHandler<EchoRequest, Result<int>> _decorated = null!;
    private IHandler<EchoRequest, Result<int>> _decoratedWithAfterCommit = null!;
    private SuspendingEchoHandler _suspendingDirect = null!;
    private IHandler<EchoRequest, Result<int>> _suspendingDecorated = null!;
    private IHandler<EchoRequest, Result<int>> _anonymousOperation = null!;
    private IHandler<EchoRequest, Result<int>> _authorizedOperation = null!;
    private IOperation<EchoRequest, Result<int>> _authorizedOperationWayIn = null!;
    private IHandler<EchoRequest, Result<int>> _handlerThatIsNoOperation = null!;
    private IHandler<EchoRequest, Result<int>> _decoratedWithAsyncPassThrough = null!;
    private ApplicationCall.Scope _applicationCall;
    private ActivityListener? _listener;
    private readonly EchoRequest _request = new(7);

    private static CancellationToken Ct => CancellationToken.None;

    [GlobalSetup]
    public void Setup() {
        if (TracingListener) {
            // A real listener on the handler source: the observability decorator now starts an Activity per
            // call (its HasListeners() fast path is off), so these rows show the active-tracing cost.
            _listener = new ActivityListener {
                ShouldListenTo = source => source.Name == HandlerTelemetry.ActivitySourceName,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                    ActivitySamplingResult.AllDataAndRecorded
            };
            ActivitySource.AddActivityListener(_listener);
        }

        _provider = BuildProvider(contributor: null);
        _hostProvider = BuildProvider(PassThroughContributor.Instance);
        _direct = new EchoHandler();
        // A long-lived scope holds the cached decorated chain for the per-call-cost arm.
        _scope = _provider.CreateScope();
        _decorated = _scope.ServiceProvider.GetRequiredService<IHandler<EchoRequest, Result<int>>>();

        // The generated chain once IAfterCommit is registered (ADR-0123): the after-commit decorator just inside
        // observability. The handler enqueues nothing, which is the common case the decorator must keep cheap.
        var echoMetadata = new HandlerMetadata(typeof(EchoHandler), typeof(EchoRequest), typeof(Result<int>));
        _decoratedWithAfterCommit = new ObservabilityDecorator<EchoRequest, Result<int>>(
            new AfterCommitDecorator<EchoRequest, Result<int>>(new EchoHandler(), new AfterCommitWork(), echoMetadata),
            "bench.echo.after-commit",
            echoMetadata,
            [],
            _provider.GetService<ILoggerFactory>());

        _suspendingDirect = new SuspendingEchoHandler();
        _suspendingDecorated = new ObservabilityDecorator<EchoRequest, Result<int>>(
            _suspendingDirect,
            "bench.echo.suspending",
            new HandlerMetadata(typeof(SuspendingEchoHandler), typeof(EchoRequest), typeof(Result<int>)),
            [],
            _provider.GetService<ILoggerFactory>());

        // The three stages the generator puts in the authorization slot (AppendAuthorizationDecorator), each in the
        // chain of Decorated: inside the Outer slot and observability, outside the Admitted and Inner slots, which add
        // nothing without a host contributor.
        var loggerFactory = _provider.GetService<ILoggerFactory>();
        _anonymousOperation = Observed(
            new ApplicationCallDecorator<EchoRequest, Result<int>>(new EchoHandler()), "bench.echo.anonymous");

        // The implicit requirement of an operation (ADR-0141), decided by the default authorizer for an authenticated
        // caller to whom the host grants the permission named like the operation.
        const string operationPermission = "bench.echo.authorized";
        var authorizer = new ClaimsAuthorizer(
            BenchUser.Instance,
            [],
            new DenyingResourceAuthorizer(),
            new AuthorizationOptions().GrantToAuthenticated(operationPermission),
            NullLogger<ClaimsAuthorizer>.Instance);
        _authorizedOperation = Observed(
            new AuthorizationDecorator<EchoRequest, Result<int>>(
                new EchoHandler(), EchoMetadata, authorizer, operationPermission),
            operationPermission);
        _authorizedOperationWayIn = new Operation<EchoRequest, Result<int>>(Observed(
            new AuthorizationDecorator<EchoRequest, Result<int>>(
                new EchoHandler(), EchoMetadata, authorizer, operationPermission, checksCaller: true),
            operationPermission));

        _handlerThatIsNoOperation = Observed(
            new ApplicationCallGuardDecorator<EchoRequest, Result<int>>(
                new EchoHandler(), EchoMetadata, new AuthorizationOptions(), loggerFactory),
            "bench.echo.no-operation");

        _decoratedWithAsyncPassThrough = Observed(
            new AsyncPassThroughDecorator<EchoRequest, Result<int>>(new EchoHandler()), "bench.echo.async-pass-through");

        IHandler<EchoRequest, Result<int>> Observed(IHandler<EchoRequest, Result<int>> inner, string name) {
            return new ObservabilityDecorator<EchoRequest, Result<int>>(
                inner, name, EchoMetadata, [], loggerFactory);
        }
    }

    // A handler that is no operation is sent from inside an application call: the call is begun once here, on the thread
    // that runs the workload, so the arm measures the send without the begin. The arm refuses to report a refused call.
    [GlobalSetup(Target = nameof(SentHandlerThatIsNoOperation))]
    public void SetupInsideApplicationCall() {
        Setup();
        _applicationCall = ApplicationCall.Begin();
    }

    private static readonly HandlerMetadata EchoMetadata =
        new(typeof(EchoHandler), typeof(EchoRequest), typeof(Result<int>));

    // The shape the handler registration generator emits for a handler outside the host's assembly, without the stage it
    // puts in the authorization slot (see the summary): the concrete handler scoped, and IHandler<TReq, TResp> a scoped
    // factory that builds the decorator chain per resolution — the host contributor's slots, then one always-on
    // observability decorator (merged tracing + context enrichment), outermost.
    private static ServiceProvider BuildProvider(IHandlerPipelineContributor? contributor) {
        var services = new ServiceCollection();
        services.AddScoped<EchoHandler>();
        services.AddScoped<IHandler<EchoRequest, Result<int>>>(static sp => BuildChain(sp));
        // The way in, as the generator registers it for an operation: the chain built a second time behind the adapter.
        services.AddScoped<IOperation<EchoRequest, Result<int>>>(static sp =>
            new Operation<EchoRequest, Result<int>>(BuildChain(sp)));
        services.AddElarionHandlerSender();
        services.AddElarionOperationSender();
        if (contributor is not null)
            services.AddSingleton(contributor);

        return services.BuildServiceProvider();
    }

    private static IHandler<EchoRequest, Result<int>> BuildChain(IServiceProvider sp) {
        IHandler<EchoRequest, Result<int>> handler = sp.GetRequiredService<EchoHandler>();
        var metadata = new HandlerMetadata(typeof(EchoHandler), typeof(EchoRequest), typeof(Result<int>));
        var host = HandlerPipelineContributions.Resolve(sp, metadata, ref _hostContribution);
        if (host is not null) handler = host.Decorate(PipelineSlot.Inner, handler, sp, null);
        if (host is not null) handler = host.Decorate(PipelineSlot.Admitted, handler, sp, null);
        if (host is not null) handler = host.Decorate(PipelineSlot.Outer, handler, sp, null);
        handler = new ObservabilityDecorator<EchoRequest, Result<int>>(
            handler,
            "bench.echo",
            metadata,
            sp.GetServices<IHandlerContextEnricher>(),
            sp.GetService<ILoggerFactory>());
        return handler;
    }

    private static HandlerPipelineContributionCache<EchoRequest, Result<int>>? _hostContribution;

    [GlobalCleanup]
    public void Cleanup() {
        _applicationCall.Dispose();
        _scope.Dispose();
        _provider.Dispose();
        _hostProvider.Dispose();
        _listener?.Dispose();
    }

    // Every arm awaits the handler and returns the unwrapped value: an identical async shape across
    // arms (all await one synchronously-completed ValueTask), so the delta over the baseline is purely
    // the decorators / DI resolution — and the returned int keeps the trivial handler from being
    // optimized to nothing.

    [Benchmark(Baseline = true)]
    public async ValueTask<int> DirectCall() {
        var result = await _direct.HandleAsync(_request, Ct);
        return result.Value;
    }

    [Benchmark]
    public async ValueTask<int> Decorated() {
        var result = await _decorated.HandleAsync(_request, Ct);
        return result.Value;
    }

    [Benchmark]
    public async ValueTask<int> AnonymousOperation() {
        var result = await _anonymousOperation.HandleAsync(_request, Ct);
        return result.Value;
    }

    [Benchmark]
    public async ValueTask<int> AuthorizedOperation() {
        var result = await _authorizedOperation.HandleAsync(_request, Ct);
        return result.IsSuccess ? result.Value : throw new InvalidOperationException("The caller was refused.");
    }

    [Benchmark]
    public async ValueTask<int> AuthorizedOperationThroughTheWayIn() {
        var result = await _authorizedOperationWayIn.HandleAsync(_request, Ct);
        return result.IsSuccess ? result.Value : throw new InvalidOperationException("The caller was refused.");
    }

    [Benchmark]
    public async ValueTask<int> SentHandlerThatIsNoOperation() {
        var result = await _handlerThatIsNoOperation.HandleAsync(_request, Ct);
        return result.IsSuccess
            ? result.Value
            : throw new InvalidOperationException("The guard refused the call: the workload ran outside the application call.");
    }

    [Benchmark]
    public async ValueTask<int> DecoratedWithAsyncPassThrough() {
        var result = await _decoratedWithAsyncPassThrough.HandleAsync(_request, Ct);
        return result.Value;
    }

    [Benchmark]
    public async ValueTask<int> DecoratedWithAfterCommit() {
        var result = await _decoratedWithAfterCommit.HandleAsync(_request, Ct);
        return result.Value;
    }

    // A fresh scope + resolve the BARE concrete handler (no decorators) + call. In a real minimal API
    // the request scope already exists, so subtracting this from ResolveScopedAndCall isolates the
    // per-request cost of the chain without the authorization-slot stage.
    [Benchmark]
    public async ValueTask<int> ScopeAndBareHandler() {
        using var scope = _provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<EchoHandler>();
        var result = await handler.HandleAsync(_request, Ct);
        return result.Value;
    }

    [Benchmark]
    public async ValueTask<int> ResolveScopedAndCall() {
        using var scope = _provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<IHandler<EchoRequest, Result<int>>>();
        var result = await handler.HandleAsync(_request, Ct);
        return result.Value;
    }

    [Benchmark]
    public async ValueTask<int> ResolveScopedWithHostWideDecorator() {
        using var scope = _hostProvider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<IHandler<EchoRequest, Result<int>>>();
        var result = await handler.HandleAsync(_request, Ct);
        return result.Value;
    }

    [Benchmark]
    public async ValueTask<int> ViaHandlerSender() {
        using var scope = _provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<IHandlerSender>();
        var result = await sender.SendAsync<EchoRequest, int>(_request, Ct);
        return result.Value;
    }

    [Benchmark]
    public async ValueTask<int> ResolveWayInScopedAndCall() {
        using var scope = _provider.CreateScope();
        var operation = scope.ServiceProvider.GetRequiredService<IOperation<EchoRequest, Result<int>>>();
        var result = await operation.HandleAsync(_request, Ct);
        return result.Value;
    }

    [Benchmark]
    public async ValueTask<int> ViaOperationSender() {
        using var scope = _provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<IOperationSender>();
        var result = await sender.SendAsync<EchoRequest, int>(_request, Ct);
        return result.Value;
    }

    [Benchmark]
    public async ValueTask<int> SuspendingDirectCall() {
        var result = await _suspendingDirect.HandleAsync(_request, Ct);
        return result.Value;
    }

    [Benchmark]
    public async ValueTask<int> SuspendingDecorated() {
        var result = await _suspendingDecorated.HandleAsync(_request, Ct);
        return result.Value;
    }

    // --- The handler under test (manual wiring mirrors the generator). ---

    public sealed record EchoRequest(int Value);

    public sealed class EchoHandler : IHandler<EchoRequest, Result<int>> {
        public ValueTask<Result<int>> HandleAsync(EchoRequest request, CancellationToken ct) {
            Result<int> result = request.Value + 1;
            return new ValueTask<Result<int>>(result);
        }
    }

    /// <summary>
    /// Written the way an application handler usually is — a plain <c>async</c> method, no pooling builder — and
    /// suspending once, as a handler awaiting a database call does.
    /// </summary>
    public sealed class SuspendingEchoHandler : IHandler<EchoRequest, Result<int>> {
        public async ValueTask<Result<int>> HandleAsync(EchoRequest request, CancellationToken ct) {
            await Task.Yield();
            return request.Value + 1;
        }
    }

    // What the bootstrapper generates for a host with one host-wide decorator in the Outer slot and no AppliesTo.
    private sealed class PassThroughContributor : IHandlerPipelineContributor {
        public static readonly PassThroughContributor Instance = new();

        public IHandlerPipelineContribution<TRequest, TResponse> Contribute<TRequest, TResponse>(HandlerMetadata handler) =>
            new Contribution<TRequest, TResponse>();

        private sealed class Contribution<TRequest, TResponse> : IHandlerPipelineContribution<TRequest, TResponse> {
            public IHandler<TRequest, TResponse> Decorate(
                PipelineSlot slot, IHandler<TRequest, TResponse> handler, IServiceProvider services,
                ICollection<PipelineStep>? steps) {
                if (slot != PipelineSlot.Outer)
                    return handler;

                steps?.Add(new PipelineStep(typeof(PassThroughDecorator<,>), true));
                return new PassThroughDecorator<TRequest, TResponse>(handler);
            }
        }
    }

    public sealed class PassThroughDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
        : IHandler<TRequest, TResponse> {
        public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) => inner.HandleAsync(request, ct);
    }

    // ApplicationCallDecorator without the application call: the same async method around the inner handler.
    public sealed class AsyncPassThroughDecorator<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
        : IHandler<TRequest, TResponse> {
        public async ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
            return await inner.HandleAsync(request, ct).ConfigureAwait(false);
        }
    }

    // An authenticated caller without roles or claims; the host's grant gives it the operation's permission.
    private sealed class BenchUser : ICurrentUser {
        public static readonly BenchUser Instance = new();

        public string UserId => "bench-user";
        public string? Email => null;
        public IReadOnlyList<string> Roles => [];
        public bool IsAuthenticated => true;

        public bool IsInRole(string role) {
            return false;
        }
    }

    // The echo operation declares no [RequireResource], so the authorizer never asks this.
    private sealed class DenyingResourceAuthorizer : IResourceAuthorizer {
        public ValueTask<bool> AuthorizeResourceAsync(ResourceAuthorizationContext context, CancellationToken ct) {
            return ValueTask.FromResult(false);
        }
    }
}
