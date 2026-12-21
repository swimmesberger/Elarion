using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Results;
using Xunit;

namespace Elarion.Tests.Abstractions;

public sealed class ResultUnitTests {
    [Fact]
    public void Unit_AllValuesAreEqual() {
        var a = Unit.Value;
        var b = default(Unit);

        a.Should().Be(b);
        (a == b).Should().BeTrue();
        (a != b).Should().BeFalse();
        a.GetHashCode().Should().Be(b.GetHashCode());
    }

    [Fact]
    public void Result_Success_IsSuccess() {
        var result = Result.Success();

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public void Result_SuccessOfValue_InfersTheResultOfAStream() {
        var result = Result.Success(Numbers());

        TypeOf(result).Should().Be(typeof(Result<IAsyncEnumerable<int>>));
        result.IsSuccess.Should().BeTrue();

        static async IAsyncEnumerable<int> Numbers() {
            await Task.Yield();
            yield return 1;
        }
    }

    [Fact]
    public void Result_SuccessOfValue_InfersAPlainValue() {
        var result = Result.Success(42);

        TypeOf(result).Should().Be(typeof(Result<int>));
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(42);
    }

    [Fact]
    public void Result_SuccessOfValue_InfersANullableValue() {
        int? noNumber = null;
        string? noText = null;

        var number = Result.Success(noNumber);
        Result<string?> text = Result.Success(noText);

        TypeOf(number).Should().Be(typeof(Result<int?>));
        number.IsSuccess.Should().BeTrue();
        number.Value.Should().BeNull();
        text.IsSuccess.Should().BeTrue();
        text.Value.Should().BeNull();
    }

    [Fact]
    public async Task StreamHandler_ReturnsResultSuccessOfALocalIterator_WhoseItemsStayLazy() {
        var handler = new ReportRowsHandler();

        var accepted = await handler.HandleAsync(new ReportRows("weekly"), CancellationToken.None);
        var rejected = await handler.HandleAsync(new ReportRows("missing"), CancellationToken.None);

        accepted.IsSuccess.Should().BeTrue();
        handler.Yielded.Should().Be(0);
        var rows = new List<int>();
        await foreach (var row in accepted.Value)
            rows.Add(row);
        rows.Should().Equal(3, 5, 8);
        handler.Yielded.Should().Be(3);
        rejected.IsSuccess.Should().BeFalse();
        rejected.Error.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public void Result_Failure_CarriesError() {
        var error = AppError.NotFound("missing");

        var result = Result.Failure(error);

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().BeSameAs(error);
    }

    [Fact]
    public void Result_ImplicitFromAppError_IsFailure() {
        Result result = AppError.Validation("bad");

        result.IsSuccess.Should().BeFalse();
        result.Error.Kind.Should().Be(ErrorKind.Validation);
    }

    [Fact]
    public void DefaultResult_ErrorIsInternalSentinel_NotNull() {
        // default(Result) is a failure with no backing error; transports translate Error, so the getter
        // must yield a well-defined internal-shaped sentinel instead of null.
        var result = default(Result);

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().NotBeNull();
        result.Error.Kind.Should().Be(ErrorKind.Internal);
        result.Error.Message.Should().Contain("Uninitialized");
    }

    [Fact]
    public void DefaultResultOfT_ErrorIsInternalSentinel_NotNull() {
        var result = default(Result<string>);

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().NotBeNull();
        result.Error.Kind.Should().Be(ErrorKind.Internal);
        result.Error.Message.Should().Contain("Uninitialized");
    }

    [Fact]
    public void ConstructedResults_KeepTheirOwnError() {
        var error = AppError.NotFound("missing");

        Result.Failure(error).Error.Should().BeSameAs(error);
        Result<string>.Failure(error).Error.Should().BeSameAs(error);
        Result<string>.Success("ok").IsSuccess.Should().BeTrue();
        Result<string>.Success("ok").Value.Should().Be("ok");
    }

    [Fact]
    public void Result_ConvertsToResultUnit_PreservingSuccess() {
        Result<Unit> success = Result.Success();
        Result<Unit> failure = Result.Failure(AppError.Conflict("dup"));

        success.IsSuccess.Should().BeTrue();
        success.Value.Should().Be(Unit.Value);
        failure.IsSuccess.Should().BeFalse();
        failure.Error.Kind.Should().Be(ErrorKind.Conflict);
    }

    [Fact]
    public async Task IHandlerOfT_BridgesToTwoArgViaDefaultInterfaceMethod() {
        IHandler<Ping, Result<Unit>> handler = new PingHandler();

        var ok = await handler.HandleAsync(new Ping(true), CancellationToken.None);
        var fail = await handler.HandleAsync(new Ping(false), CancellationToken.None);

        ok.IsSuccess.Should().BeTrue();
        ok.Value.Should().Be(Unit.Value);
        fail.IsSuccess.Should().BeFalse();
        fail.Error.Kind.Should().Be(ErrorKind.BusinessRule);
    }

    private static Type TypeOf<T>(T value) {
        return typeof(T);
    }

    private sealed record ReportRows(string ReportId);

    // The shape the published page recommends: an async startup that loads what the check needs, an AppError
    // returned directly, and a local iterator that reaches the loaded data through the closure.
    private sealed class ReportRowsHandler : IStreamHandler<ReportRows, int> {
        private readonly Dictionary<string, int[]> _reports = new() { ["weekly"] = [3, 5, 8] };

        public int Yielded { get; private set; }

        public async ValueTask<Result<IAsyncEnumerable<int>>> HandleAsync(ReportRows request, CancellationToken ct) {
            var report = await FindAsync(request.ReportId);
            if (report is null) return AppError.NotFound($"Report {request.ReportId} not found.");

            return Result.Success(Rows(ct));

            async IAsyncEnumerable<int> Rows([EnumeratorCancellation] CancellationToken token = default) {
                foreach (var row in report) {
                    await Task.Yield();
                    token.ThrowIfCancellationRequested();
                    Yielded++;
                    yield return row;
                }
            }
        }

        private async ValueTask<int[]?> FindAsync(string reportId) {
            await Task.Yield();
            return _reports.GetValueOrDefault(reportId);
        }
    }

    private sealed record Ping(bool Allow);

    private sealed class PingHandler : IHandler<Ping> {
        public ValueTask<Result> HandleAsync(Ping request, CancellationToken ct) {
            return ValueTask.FromResult(
                request.Allow ? Result.Success() : Result.Failure(AppError.BusinessRule("denied")));
        }
    }
}
