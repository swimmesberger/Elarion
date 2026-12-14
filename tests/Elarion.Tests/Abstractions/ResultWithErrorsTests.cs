using AwesomeAssertions;
using Elarion.Abstractions;
using Xunit;

namespace Elarion.Tests.Abstractions;

/// <summary>
/// The result with declared errors as a C# union (ADR-0170, spec 0038 FR-001): a handler returns the value, a declared
/// error or an <see cref="AppError"/> directly, and a caller's switch over the cases is exhaustive. The result
/// describes a declared error itself and takes its description back as the case (ADR-0210, FR-004, FR-014). The
/// declared errors here get their members from the contracts generator, as in an application.
/// </summary>
public sealed partial class ResultWithErrorsTests {
    [DeclaredError("orders.not_found", ErrorKind.NotFound)]
    private sealed partial record OrderNotFound(int Id);

    [DeclaredError("orders.closed", ErrorKind.Conflict, Message = "The order is closed.")]
    private sealed partial record OrderClosed;

    [DeclaredError("orders.refused", ErrorKind.BusinessRule)]
    private sealed partial record OrderRefused(string Message);

    [DeclaredError("orders.held", ErrorKind.Forbidden, Message = "The order is held.")]
    private sealed partial record OrderHeld(string? Message);

    [DeclaredError("orders.too_large", ErrorKind.Validation)]
    private readonly partial record struct OrderTooLarge(int Lines);

    // A member named like one of the interface's is the error's own: the generated members are explicit.
    [DeclaredError("orders.wrong_kind", ErrorKind.Validation)]
    private sealed partial record OrderOfWrongKind(string Kind, string Code);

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
        Result<int, OrderNotFound, OrderClosed, OrderRefused, OrderHeld, OrderTooLarge, OrderOfWrongKind> result =
            new OrderOfWrongKind("standing", "S-1");

        (result is OrderOfWrongKind { Kind: "standing", Code: "S-1" }).Should().BeTrue();
        (result is OrderTooLarge).Should().BeFalse();
        result.IsSuccess.Should().BeFalse();
        result.Error.Code.Should().Be("orders.wrong_kind");
    }

    [Fact]
    public void ADeclaredError_IsDescribedAsAnAppError_WithItsCodeKindAndItselfAsData() {
        var missing = new OrderNotFound(4);
        Result<string, OrderNotFound, OrderClosed> result = missing;

        var error = result.Error;

        error.Code.Should().Be("orders.not_found");
        error.Kind.Should().Be(ErrorKind.NotFound);
        error.Data.Should().BeSameAs(missing);
    }

    [Fact]
    public void TheMessage_IsTheErrorsOwnProperty_ThenTheAttributes_ThenASentenceForTheKind() {
        Message(new OrderRefused("The customer is over the limit.")).Should().Be("The customer is over the limit.");
        Message(new OrderHeld("Held by the auditor.")).Should().Be("Held by the auditor.");
        Message(new OrderHeld(null)).Should().Be("The order is held.");
        Message(new OrderClosed()).Should().Be("The order is closed.");
        Message(new OrderNotFound(1)).Should().Be("The resource was not found.");
        Message(new OrderTooLarge(900)).Should().Be("The request is not valid.");
    }

    [Fact]
    public void AnAppErrorThatIsWhatACaseDescribes_IsTheCase() {
        // What a forwarded failure and a replayed one are: the description of a case, handed back as an error.
        var missing = new OrderNotFound(4);
        Result<string, OrderNotFound, OrderClosed> first = missing;
        var described = first.Error;

        var failed = Result<string, OrderNotFound, OrderClosed>.Failure(described);
        Result<string, OrderNotFound, OrderClosed> returned = described;

        (failed is OrderNotFound held && ReferenceEquals(held, missing)).Should().BeTrue();
        (returned is OrderNotFound).Should().BeTrue();
    }

    [Fact]
    public void AnAppErrorWithACaseAsData_UnderAnotherCode_StaysAnAppError() {
        var forwarded = AppError.NotFound("The resource was not found.", "warehouse.order_unknown", new OrderNotFound(4));

        var result = Result<string, OrderNotFound, OrderClosed>.Failure(forwarded);

        (result is OrderNotFound).Should().BeFalse();
        result.Error.Should().BeSameAs(forwarded);
    }

    [Fact]
    public void AnErrorAStageChanged_KeepsTheChange_AndIsNotTheCaseAgain() {
        // Turning it back into the case would describe it anew and undo what the stage did, on the wire as well.
        Result<string, OrderNotFound> result = new OrderNotFound(4);

        var reworded = Result<string, OrderNotFound>.Failure(result.Error with { Message = "Order 4 was archived on Monday." });
        var hidden = Result<string, OrderNotFound>.Failure(result.Error with { Kind = ErrorKind.Forbidden });

        (reworded is OrderNotFound).Should().BeFalse();
        reworded.Error.Message.Should().Be("Order 4 was archived on Monday.");
        reworded.Error.Data.Should().Be(new OrderNotFound(4), "the error still carries what the handler answered");
        (hidden is OrderNotFound).Should().BeFalse();
        hidden.Error.Kind.Should().Be(ErrorKind.Forbidden);
    }

    [Fact]
    public void AnErrorWithItsOwnMessage_IsTheCase_OnlyUnderThatMessage() {
        Result<string, OrderRefused> refused = new OrderRefused("The order exceeds the credit limit.");

        var same = Result<string, OrderRefused>.Failure(refused.Error);
        var other = Result<string, OrderRefused>.Failure(refused.Error with { Message = "Refused." });

        (same is OrderRefused { Message: "The order exceeds the credit limit." }).Should().BeTrue();
        (other is OrderRefused).Should().BeFalse();
    }

    [Fact]
    public void AStructError_IsDescribedAndTakenBack() {
        Result<string, OrderTooLarge> result = new OrderTooLarge(900);

        var back = Result<string, OrderTooLarge>.Failure(result.Error);

        (back is OrderTooLarge { Lines: 900 }).Should().BeTrue();
    }

    [Fact]
    public void ADefaultResult_DescribesItselfAsAnInternalError() {
        Result<string, OrderNotFound> result = default;

        result.Error.Kind.Should().Be(ErrorKind.Internal);
    }

    [Fact]
    public void AStage_RebuildsEitherResult_ThroughTheValueContract() {
        Upper<Result<string>>(Result<string>.Success("a")).Value.Should().Be("A");
        Upper<Result<string, OrderNotFound>>("a").Value.Should().Be("A");
        Result<string, OrderNotFound> missing = new OrderNotFound(4);
        (Upper(missing) is OrderNotFound { Id: 4 }).Should().BeTrue();
    }

    // What a pipeline stage does with a response it rebuilds: nothing but the contract is named.
    private static TResult Upper<TResult>(TResult result) where TResult : IValueResult<TResult, string> {
        return result.IsSuccess ? TResult.Success(result.Value.ToUpperInvariant()) : TResult.Failure(result.Error);
    }

    [Fact]
    public void AResultThatPassesThrough_AllocatesNothing() {
        Result<string, OrderNotFound> result = new OrderNotFound(4);
        var passes = 0;
        for (var i = 0; i < 1_000; i++) passes += Pass(result).IsSuccess ? 0 : 1;

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100_000; i++) passes += Pass(result).IsSuccess ? 0 : 1;
        var perCall = (GC.GetAllocatedBytesForCurrentThread() - before) / 100_000d;

        passes.Should().Be(101_000);
        perCall.Should().BeLessThan(1, "a stage that only inspects a result builds no AppError for it");
    }

    // A stage constrained to the result contract asks the struct itself, which never boxes; ResultInspection, for an
    // unconstrained response, boxes until the JIT has optimised it, which a test cannot wait for.
    private static TResult Pass<TResult>(TResult result) where TResult : IResultError {
        return result.IsSuccess ? default! : result;
    }

    private static string Message<TError>(TError error) where TError : IDeclaredError<TError> {
        Result<string, TError> result = error;
        return result.Error.Message;
    }
}
