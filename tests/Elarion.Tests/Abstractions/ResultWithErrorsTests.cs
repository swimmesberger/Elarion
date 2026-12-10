using AwesomeAssertions;
using Elarion.Abstractions;
using Xunit;

namespace Elarion.Tests.Abstractions;

/// <summary>
/// The result with declared errors as a C# union (ADR-0170, spec 0038 FR-001): a handler returns the value, a declared
/// error or an <see cref="AppError"/> directly, and a caller's switch over the cases is exhaustive.
/// </summary>
public sealed class ResultWithErrorsTests {
    [DeclaredError("orders.not_found", ErrorKind.NotFound)]
    private sealed record OrderNotFound(int Id);

    [DeclaredError("orders.closed", ErrorKind.Conflict)]
    private sealed record OrderClosed;

    private static Result<string, OrderNotFound, OrderClosed> Find(int id) {
        return id switch {
            0 => new OrderNotFound(id),
            1 => new OrderClosed(),
            2 => AppError.Forbidden("no"),
            _ => $"order {id}"
        };
    }

    // The switch names every case and no discard: it compiles without a warning only because it is exhaustive.
    private static string Describe(Result<string, OrderNotFound, OrderClosed> result) {
        return result switch {
            string order => order,
            OrderNotFound missing => $"missing {missing.Id}",
            OrderClosed => "closed",
            AppError error => $"error {error.Code}"
        };
    }

    [Fact]
    public void EachCase_ConvertsImplicitly_AndAnExhaustiveSwitchReadsIt() {
        Describe(Find(0)).Should().Be("missing 0");
        Describe(Find(1)).Should().Be("closed");
        Describe(Find(2)).Should().Be("error forbidden");
        Describe(Find(7)).Should().Be("order 7");
    }

    [Fact]
    public void TheSuccessValue_IsReadLikeResultOfT() {
        var success = Find(7);
        success.IsSuccess.Should().BeTrue();
        success.Value.Should().Be("order 7");

        var failure = Find(0);
        failure.IsSuccess.Should().BeFalse();
        failure.Value.Should().BeNull();
        failure.ToString().Should().Be("Failure(OrderNotFound { Id = 0 })");
    }

    [Fact]
    public void ADefaultResult_HoldsAnInternalError_SoASwitchNeverMeetsNull() {
        Result<string, OrderNotFound> result = default;

        result.IsSuccess.Should().BeFalse();
        var error = result switch {
            string => null,
            OrderNotFound => null,
            AppError appError => appError
        };
        error.Should().NotBeNull();
        error!.Kind.Should().Be(ErrorKind.Internal);
    }

    [Fact]
    public void ANullError_IsRefused() {
        var create = () => {
            Result<string, OrderNotFound> result = (OrderNotFound)null!;
            return result;
        };

        create.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void TheWidestResult_HasSixDeclaredErrors_AndHoldsTheSixth() {
        var id = Guid.NewGuid();
        Result<int, OrderNotFound, OrderClosed, string, Uri, Version, Guid> result = id;

        (result is Guid held && held == id).Should().BeTrue();
        (result is Version).Should().BeFalse();
        result.IsSuccess.Should().BeFalse();
    }
}
