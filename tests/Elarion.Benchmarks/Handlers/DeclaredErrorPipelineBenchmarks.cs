using BenchmarkDotNet.Attributes;
using Elarion.Abstractions;
using Elarion.Abstractions.Diagnostics;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;

namespace Elarion.Benchmarks.Handlers;

/// <summary>
/// What a declared error costs on its way through the pipeline (ADR-0210). The pipeline of a handler that returns
/// <c>Result&lt;T, TError…&gt;</c> is built over that result, so a stage hands the case on as it got it; the
/// <see cref="AppError"/> that describes it is built once, where a transport asks for it.
/// <list type="bullet">
/// <item><c>DirectCall</c> — the bare handler: the floor. It returns one instance of the error, so the row shows
/// what the result itself costs, which is nothing.</item>
/// <item><c>ThroughThePipeline</c> — the always-on observability stage over the handler's own result, the way a caller
/// in process gets it. The claim is that this row allocates <b>zero bytes</b>.</item>
/// <item><c>ThroughAStageThatReadsTheError</c> — the same pipeline under a stage that asks for the failure as an
/// <see cref="AppError"/>, as the audit and the idempotency stage do, through <see cref="ResultInspection"/>, which
/// knows the response only as a type parameter. The claim is that this row allocates the one <see cref="AppError"/>
/// and no box of the result, with and without profile-guided optimization (<c>DOTNET_TieredPGO=0</c>).</item>
/// <item><c>AsATransportReadsIt</c> — the same pipeline behind <see cref="ErrorUnionHandler{TRequest,TResponse,TResult}"/>,
/// which is what a transport resolves: one <see cref="AppError"/> per failed call, built at the boundary.</item>
/// <item><c>AnAppErrorOfTheHandlersOwn</c> — a handler that returns <c>Result&lt;T&gt;</c> and builds the
/// <see cref="AppError"/> itself: what a failure cost before errors were declared, for comparison with the row
/// above.</item>
/// </list>
///
///   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*DeclaredErrorPipeline*"
/// </summary>
[MemoryDiagnoser]
public partial class DeclaredErrorPipelineBenchmarks {
    private RefusingHandler _direct = null!;
    private IHandler<EchoRequest, Result<int, EchoRefused>> _pipeline = null!;
    private IHandler<EchoRequest, Result<int, EchoRefused>> _reading = null!;
    private IHandler<EchoRequest, Result<int>> _transport = null!;
    private IHandler<EchoRequest, Result<int>> _appError = null!;
    private readonly EchoRequest _request = new(7);

    private static CancellationToken Ct => CancellationToken.None;

    [GlobalSetup]
    public void Setup() {
        _direct = new RefusingHandler();
        _pipeline = new ObservabilityDecorator<EchoRequest, Result<int, EchoRefused>>(
            _direct,
            "bench.refuse",
            new HandlerMetadata(typeof(RefusingHandler), typeof(EchoRequest), typeof(Result<int, EchoRefused>)),
            [],
            null);
        _reading = new ErrorReadingStage<EchoRequest, Result<int, EchoRefused>>(_pipeline);
        _transport = new ErrorUnionHandler<EchoRequest, int, Result<int, EchoRefused>>(_pipeline);
        _appError = new ObservabilityDecorator<EchoRequest, Result<int>>(
            new AppErrorHandler(),
            "bench.refuse.app-error",
            new HandlerMetadata(typeof(AppErrorHandler), typeof(EchoRequest), typeof(Result<int>)),
            [],
            null);
    }

    // Every arm awaits the handler, as application code does, and returns something read from the result.

    [Benchmark(Baseline = true)]
    public async ValueTask<bool> DirectCall() {
        var result = await _direct.HandleAsync(_request, Ct);
        return result.IsSuccess;
    }

    [Benchmark]
    public async ValueTask<bool> ThroughThePipeline() {
        var result = await _pipeline.HandleAsync(_request, Ct);
        return result is EchoRefused;
    }

    [Benchmark]
    public async ValueTask<bool> ThroughAStageThatReadsTheError() {
        var result = await _reading.HandleAsync(_request, Ct);
        return result is EchoRefused;
    }

    [Benchmark]
    public async ValueTask<string> AsATransportReadsIt() {
        var result = await _transport.HandleAsync(_request, Ct);
        return result.Error.Code;
    }

    [Benchmark]
    public async ValueTask<string> AnAppErrorOfTheHandlersOwn() {
        var result = await _appError.HandleAsync(_request, Ct);
        return result.Error.Code;
    }

    public sealed record EchoRequest(int Value);

    [DeclaredError("bench.refused", ErrorKind.BusinessRule, Message = "Refused.")]
    public sealed partial record EchoRefused;

    public sealed class RefusingHandler : IHandler<EchoRequest, Result<int, EchoRefused>> {
        private static readonly EchoRefused Refused = new();

        public ValueTask<Result<int, EchoRefused>> HandleAsync(EchoRequest request, CancellationToken ct) {
            Result<int, EchoRefused> result = Refused;
            return new ValueTask<Result<int, EchoRefused>>(result);
        }
    }

    // What the audit stage does with a failure: it has no constraint on the response to read the error through.
    public sealed class ErrorReadingStage<TRequest, TResponse>(IHandler<TRequest, TResponse> inner)
        : IHandler<TRequest, TResponse> {
        public ErrorKind LastKind { get; private set; }

        public async ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
            var response = await inner.HandleAsync(request, ct).ConfigureAwait(false);
            if (ResultInspection.TryGetError(response, out var error))
                LastKind = error.Kind;

            return response;
        }
    }

    public sealed class AppErrorHandler : IHandler<EchoRequest, Result<int>> {
        public ValueTask<Result<int>> HandleAsync(EchoRequest request, CancellationToken ct) {
            Result<int> result = AppError.BusinessRule("Refused.", "bench.refused");
            return new ValueTask<Result<int>>(result);
        }
    }
}
