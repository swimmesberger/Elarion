using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Idempotency;
using Elarion.Idempotency;
using Elarion.Pipeline;
using Xunit;

namespace Elarion.Tests.Idempotency;

/// <summary>
/// Two handlers that name one operation (<c>[Idempotent(Operation = …)]</c>, ADR-0126) share one key space: a key used
/// through one replays through the other, while handlers without an operation keep a key space each.
/// </summary>
public sealed class SharedIdempotentOperationTests {
    private static readonly JsonSerializerOptions Options = new(SharedOperationJsonContext.Default.Options);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AKeyUsedThroughOneHandler_ReplaysThroughTheOtherOfTheSameOperation() {
        var store = new InMemoryIdempotencyStore(TimeProvider.System);
        var finalise = new CountingHandler<FinaliseCommand>("INV-1");
        var approve = new CountingHandler<ApproveCommand>("INV-2");
        var id = Guid.CreateVersion7();

        var first = await Decorate(finalise, store, "invoices.finalise").HandleAsync(new FinaliseCommand(id, 3), Ct);
        var retry = await Decorate(approve, store, "invoices.finalise").HandleAsync(new ApproveCommand(id, 3), Ct);

        first.Value.Number.Should().Be("INV-1");
        retry.IsSuccess.Should().BeTrue();
        retry.Value.Number.Should().Be("INV-1");   // the stored answer of the first call, not a second finalisation
        approve.Calls.Should().Be(0);
    }

    [Fact]
    public async Task WithoutAnOperation_EachHandlerHasItsOwnKeySpace() {
        var store = new InMemoryIdempotencyStore(TimeProvider.System);
        var finalise = new CountingHandler<FinaliseCommand>("INV-1");
        var approve = new CountingHandler<ApproveCommand>("INV-2");
        var id = Guid.CreateVersion7();

        await Decorate(finalise, store, operation: null).HandleAsync(new FinaliseCommand(id, 3), Ct);
        var other = await Decorate(approve, store, operation: null).HandleAsync(new ApproveCommand(id, 3), Ct);

        other.Value.Number.Should().Be("INV-2");
        approve.Calls.Should().Be(1);
    }

    [Fact]
    public async Task TheSameKeyForAnotherRequest_IsReusedKey_AcrossTheHandlersOfAnOperation() {
        // The fingerprint binds the key to the request (here: one invoice); through the other command it still does.
        var store = new InMemoryIdempotencyStore(TimeProvider.System);
        var approve = new CountingHandler<ApproveCommand>("INV-2");

        await Decorate(new CountingHandler<FinaliseCommand>("INV-1"), store, "invoices.finalise")
            .HandleAsync(new FinaliseCommand(Guid.CreateVersion7(), 3), Ct);
        var reused = await Decorate(approve, store, "invoices.finalise")
            .HandleAsync(new ApproveCommand(Guid.CreateVersion7(), 3), Ct);

        reused.IsSuccess.Should().BeFalse();
        reused.Error.Code.Should().Be(ErrorCodes.IdempotencyKeyReused);
        approve.Calls.Should().Be(0);
    }

    [Fact]
    public async Task AnotherOperation_DoesNotShareTheKey() {
        var store = new InMemoryIdempotencyStore(TimeProvider.System);
        var approve = new CountingHandler<ApproveCommand>("INV-2");
        var id = Guid.CreateVersion7();

        await Decorate(new CountingHandler<FinaliseCommand>("INV-1"), store, "invoices.finalise")
            .HandleAsync(new FinaliseCommand(id, 3), Ct);
        var other = await Decorate(approve, store, "invoices.cancel").HandleAsync(new ApproveCommand(id, 3), Ct);

        other.Value.Number.Should().Be("INV-2");
        approve.Calls.Should().Be(1);
    }

    private static IdempotencyDecorator<TRequest, Result<Detail>> Decorate<TRequest>(
        IHandler<TRequest, Result<Detail>> inner, IIdempotencyStore store, string? operation) {
        return new IdempotencyDecorator<TRequest, Result<Detail>>(
            inner, new InMemoryUnitOfWork(), store, new FixedKey("op-1"), new DetailPolicy<TRequest>(operation),
            currentUser: null, Options);
    }

    public sealed record FinaliseCommand(Guid Id, int ExpectedVersion) : ICommand;

    // The same members as FinaliseCommand, so both serialize alike and a retry through either matches the fingerprint.
    public sealed record ApproveCommand(Guid Id, int ExpectedVersion) : ICommand;

    public sealed record Detail(string Number);

    private sealed class CountingHandler<TRequest>(string number) : IHandler<TRequest, Result<Detail>> {
        public int Calls { get; private set; }

        public ValueTask<Result<Detail>> HandleAsync(TRequest request, CancellationToken ct) {
            Calls++;
            return ValueTask.FromResult(Result<Detail>.Success(new Detail(number)));
        }
    }

    private sealed class DetailPolicy<TRequest>(string? operation) : IIdempotencyPayloadPolicy<TRequest, Result<Detail>> {
        public IdempotencyScope Scope => IdempotencyScope.Global;
        public bool KeyRequired => true;
        public bool Fingerprint => true;
        public IdempotencyConflictBehavior ConflictBehavior => IdempotencyConflictBehavior.Conflict;
        public IdempotencyFailureStorage StoreFailures => IdempotencyFailureStorage.None;
        public TimeSpan Retention => TimeSpan.FromHours(1);
        public string? Operation => operation;

        public string Serialize(Result<Detail> response, JsonSerializerOptions options) {
            return JsonSerializer.Serialize(response.Value, SharedOperationJsonContext.Default.Detail);
        }

        public Result<Detail> Deserialize(string payload, JsonSerializerOptions options) {
            return JsonSerializer.Deserialize(payload, SharedOperationJsonContext.Default.Detail)!;
        }
    }

    private sealed class FixedKey(string key) : IIdempotencyKeyAccessor {
        public bool TryGetKey([NotNullWhen(true)] out string? resolvedKey) {
            resolvedKey = key;
            return true;
        }
    }
}

[JsonSerializable(typeof(SharedIdempotentOperationTests.FinaliseCommand))]
[JsonSerializable(typeof(SharedIdempotentOperationTests.ApproveCommand))]
[JsonSerializable(typeof(SharedIdempotentOperationTests.Detail))]
internal sealed partial class SharedOperationJsonContext : JsonSerializerContext;
