using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Idempotency;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Idempotency.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Elarion.Pipeline;

namespace Elarion.Tests.Idempotency;

/// <summary>
/// End-to-end integration tests for the durable EF Core idempotency store composed with the real unit of work
/// and the idempotency decorator, against PostgreSQL. Proves the atomic single-transaction guarantee: the key
/// row commits with the business write, a duplicate never re-runs the handler, and a retry replays the result.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EfCoreIdempotencyStoreIntegrationTests(PostgreSqlIdempotencyStoreFixture fixture)
    : IClassFixture<PostgreSqlIdempotencyStoreFixture> {
    private static readonly JsonSerializerOptions Json = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string UniqueKey() {
        return $"k-{Guid.NewGuid():N}";
    }

    private IdempotencyDecorator<DemoCommand, Result<string>> BuildDecorator(
        string key,
        IdempotencyConflictBehavior conflict = IdempotencyConflictBehavior.Conflict,
        int handlerDelayMs = 0,
        TimeSpan? retention = null) {
        var context = fixture.CreateContext();
        var unitOfWork = new EfUnitOfWork<IdempotencyIntegrationDbContext>(context);
        var store = new EfCoreIdempotencyStore<IdempotencyIntegrationDbContext>(context, TimeProvider.System);
        return new IdempotencyDecorator<DemoCommand, Result<string>>(
            new DemoHandler(context, key, handlerDelayMs),
            unitOfWork,
            store,
            new FixedKeyAccessor(key),
            new DemoPolicy(conflict, retention: retention),
            new AuthenticatedUser(),
            Json);
    }

    [Fact]
    public async Task FirstCall_Commits_SecondCall_Replays_WithoutReRunning() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var key = UniqueKey();

        var first = await BuildDecorator(key).HandleAsync(new DemoCommand(1), Ct);
        first.IsSuccess.Should().BeTrue();

        // A retry with the same key replays the stored result without a second business write.
        var second = await BuildDecorator(key).HandleAsync(new DemoCommand(2), Ct);
        second.IsSuccess.Should().BeTrue();
        second.Value.Should().Be(first.Value);

        await using var verify = fixture.CreateContext();
        (await verify.DemoRows.CountAsync(row => row.IdempotencyKey == key, Ct)).Should().Be(1);
    }

    [Fact]
    public async Task PermanentKey_HasNoExpiry_SurvivesThePurge_AndStillReplays() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var permanent = UniqueKey();
        var expiring = UniqueKey();

        var first = await BuildDecorator(permanent, retention: Timeout.InfiniteTimeSpan).HandleAsync(new DemoCommand(1), Ct);
        await BuildDecorator(expiring).HandleAsync(new DemoCommand(1), Ct);

        await using (var context = fixture.CreateContext()) {
            var row = await context.IdempotencyKeys.SingleAsync(entity => entity.Key == permanent, Ct);
            row.ExpiresOnUtc.Should().BeNull();

            // Purging as if the far future had come removes the expiring key and keeps the permanent one.
            await new EfCoreIdempotencyStore<IdempotencyIntegrationDbContext>(context, TimeProvider.System)
                .PurgeCompletedAsync(DateTimeOffset.MaxValue, Ct);
            (await context.IdempotencyKeys.AnyAsync(entity => entity.Key == expiring, Ct)).Should().BeFalse();
            (await context.IdempotencyKeys.AnyAsync(entity => entity.Key == permanent, Ct)).Should().BeTrue();
        }

        var retry = await BuildDecorator(permanent, retention: Timeout.InfiniteTimeSpan).HandleAsync(new DemoCommand(2), Ct);
        retry.Value.Should().Be(first.Value);
        await using var verify = fixture.CreateContext();
        (await verify.DemoRows.CountAsync(row => row.IdempotencyKey == permanent, Ct)).Should().Be(1);
    }

    [Fact]
    public async Task ConcurrentDuplicates_ExecuteHandlerExactlyOnce() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var key = UniqueKey();

        // Fire many requests with the same key concurrently; the handler holds its transaction briefly so the
        // losers contend on the unique-constrained key row.
        var tasks = Enumerable.Range(0, 8)
            .Select(i => BuildDecorator(key, handlerDelayMs: 150).HandleAsync(new DemoCommand(i), Ct).AsTask())
            .ToArray();
        var results = await Task.WhenAll(tasks);

        // Exactly one winner did the business write; the losers 409'd or replayed — never a second execution.
        await using var verify = fixture.CreateContext();
        (await verify.DemoRows.CountAsync(row => row.IdempotencyKey == key, Ct)).Should().Be(1);

        results.Count(r => r.IsSuccess).Should().BeGreaterThanOrEqualTo(1);
        results.Where(r => !r.IsSuccess).Should().OnlyContain(r => r.Error.Kind == ErrorKind.Conflict);
    }

    [Fact]
    public async Task FingerprintMismatch_WhenKeyReusedWithDifferentBody() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var key = UniqueKey();

        var first = await BuildDecorator(key, IdempotencyConflictBehavior.Conflict)
            .HandleAsync(new DemoCommand(1), Ct);
        first.IsSuccess.Should().BeTrue();

        // Same key, different request body → fingerprint mismatch (422 → BusinessRule).
        var reused = await BuildFingerprintingDecorator(key).HandleAsync(new DemoCommand(999), Ct);
        reused.IsSuccess.Should().BeFalse();
        reused.Error.Kind.Should().Be(ErrorKind.BusinessRule);
    }

    private IdempotencyDecorator<DemoCommand, Result<string>> BuildFingerprintingDecorator(string key) {
        var context = fixture.CreateContext();
        return new IdempotencyDecorator<DemoCommand, Result<string>>(
            new DemoHandler(context, key, 0),
            new EfUnitOfWork<IdempotencyIntegrationDbContext>(context),
            new EfCoreIdempotencyStore<IdempotencyIntegrationDbContext>(context, TimeProvider.System),
            new FixedKeyAccessor(key),
            new DemoPolicy(IdempotencyConflictBehavior.Conflict, true),
            new AuthenticatedUser(),
            Json);
    }

    [Theory]
    [InlineData(IdempotencyConflictBehavior.Conflict)]
    [InlineData(IdempotencyConflictBehavior.WaitThenReplay)]
    public async Task BusinessStatements_RunAtTheSessionDefaultLockTimeout_NotTheClaimTimeout(
        IdempotencyConflictBehavior conflict) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var key = UniqueKey();

        // The session default the business phase must revert to (a fresh connection, no SET LOCAL applied).
        string sessionDefault;
        await using (var probe = fixture.CreateContext()) {
            sessionDefault = await CurrentLockTimeoutAsync(probe);
        }

        var context = fixture.CreateContext();
        var handler = new LockTimeoutProbeHandler(context);
        var decorator = new IdempotencyDecorator<DemoCommand, Result<string>>(
            handler,
            new EfUnitOfWork<IdempotencyIntegrationDbContext>(context),
            new EfCoreIdempotencyStore<IdempotencyIntegrationDbContext>(context, TimeProvider.System),
            new FixedKeyAccessor(key),
            new DemoPolicy(conflict),
            new AuthenticatedUser(),
            Json);

        var result = await decorator.HandleAsync(new DemoCommand(1), Ct);

        result.IsSuccess.Should().BeTrue();
        // The short claim lock_timeout must not govern the handler's business statements — an ordinary hot-row
        // wait inside the handler would otherwise 55P03 into a 500.
        handler.ObservedLockTimeout.Should().Be(sessionDefault);
    }

    private static Task<string> CurrentLockTimeoutAsync(IdempotencyIntegrationDbContext context) {
        return context.Database
            .SqlQueryRaw<string>("SELECT current_setting('lock_timeout') AS \"Value\"")
            .SingleAsync(Ct);
    }

    private sealed class LockTimeoutProbeHandler(IdempotencyIntegrationDbContext context)
        : IHandler<DemoCommand, Result<string>> {
        public string? ObservedLockTimeout { get; private set; }

        public async ValueTask<Result<string>> HandleAsync(DemoCommand request, CancellationToken ct) {
            ObservedLockTimeout = await CurrentLockTimeoutAsync(context);
            return Result<string>.Success("ok");
        }
    }

    [Fact]
    public async Task Inbox_ConsumerScope_DedupsPerConsumer_AndFansOutAcrossConsumers() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        // The inbox shape (ADR-0022): the key is the delivered message id; two consumers of the same event each
        // claim their own (consumer, message) row, while a redelivery to the same consumer replays.
        var messageId = UniqueKey();

        var firstDelivery = await BuildInboxDecorator(messageId, "App.SendInvoiceEmail")
            .HandleAsync(new DemoCommand(1), Ct);
        firstDelivery.IsSuccess.Should().BeTrue();

        // The sibling consumer of the same message is NOT blocked by the first consumer's claim.
        var siblingConsumer = await BuildInboxDecorator(messageId, "App.UpdateStatistics")
            .HandleAsync(new DemoCommand(1), Ct);
        siblingConsumer.IsSuccess.Should().BeTrue();

        // A redelivery to the first consumer replays without re-running its effect.
        var redelivery = await BuildInboxDecorator(messageId, "App.SendInvoiceEmail")
            .HandleAsync(new DemoCommand(1), Ct);
        redelivery.IsSuccess.Should().BeTrue();

        await using var verify = fixture.CreateContext();
        // Two business writes (one per consumer), not three — the redelivery was absorbed.
        (await verify.DemoRows.CountAsync(row => row.IdempotencyKey == messageId, Ct)).Should().Be(2);
        // The rows are namespaced under the "consumer" scope discriminator with per-consumer owners.
        var rows = await verify.Set<IdempotencyKeyEntity>()
            .Where(entity => entity.Key == messageId)
            .ToListAsync(Ct);
        rows.Should().HaveCount(2);
        rows.Should().OnlyContain(entity => entity.Scope == "consumer");
        rows.Select(entity => entity.Owner).Should().BeEquivalentTo("App.SendInvoiceEmail", "App.UpdateStatistics");
    }

    private IdempotencyDecorator<DemoCommand, Result<string>> BuildInboxDecorator(string messageId, string owner) {
        var context = fixture.CreateContext();
        return new IdempotencyDecorator<DemoCommand, Result<string>>(
            new DemoHandler(context, messageId, 0),
            new EfUnitOfWork<IdempotencyIntegrationDbContext>(context),
            new EfCoreIdempotencyStore<IdempotencyIntegrationDbContext>(context, TimeProvider.System),
            new FixedKeyAccessor(messageId),
            new InboxPolicy(owner),
            null,
            Json);
    }

    private sealed record DemoCommand(int Id) : ICommand;

    private sealed class DemoHandler(IdempotencyIntegrationDbContext context, string key, int delayMs)
        : IHandler<DemoCommand, Result<string>> {
        public async ValueTask<Result<string>> HandleAsync(DemoCommand request, CancellationToken ct) {
            context.DemoRows.Add(new DemoRow { Id = Guid.NewGuid().ToString("N"), IdempotencyKey = key });
            await context.SaveChangesAsync(ct);
            if (delayMs > 0) await Task.Delay(delayMs, ct);

            return Result<string>.Success($"receipt:{key}");
        }
    }

    private sealed class DemoPolicy(
        IdempotencyConflictBehavior conflict,
        bool fingerprint = false,
        TimeSpan? retention = null)
        : IIdempotencyPayloadPolicy<DemoCommand, Result<string>> {
        public IdempotencyScope Scope => IdempotencyScope.Global;
        public bool KeyRequired => true;
        public bool Fingerprint => fingerprint;
        public IdempotencyConflictBehavior ConflictBehavior => conflict;
        public IdempotencyFailureStorage StoreFailures => IdempotencyFailureStorage.None;
        public TimeSpan Retention => retention ?? TimeSpan.FromHours(24);

        public string Serialize(Result<string> response, JsonSerializerOptions options) {
            return JsonSerializer.Serialize(
                new StoredResult {
                    Ok = response.IsSuccess,
                    Value = response.IsSuccess ? JsonSerializer.SerializeToElement(response.Value, options) : null,
                    Error = response.IsSuccess ? null : response.Error
                },
                options);
        }

        public Result<string> Deserialize(string payload, JsonSerializerOptions options) {
            var stored = JsonSerializer.Deserialize<StoredResult>(payload, options)!;
            if (!stored.Ok)
                return Result<string>.Failure(stored.Error ?? AppError.InternalError);
            var value = stored.Value is { } element ? element.Deserialize<string>(options) : null;
            return Result<string>.Success(value!);
        }
    }

    // The inbox policy shape the generator synthesizes for a handler-form integration consumer (ADR-0022):
    // Consumer scope with the consumer identity as owner, WaitThenReplay, no fingerprint.
    private sealed class InboxPolicy(string owner)
        : IIdempotencyPayloadPolicy<DemoCommand, Result<string>> {
        public IdempotencyScope Scope => IdempotencyScope.Consumer;
        public bool KeyRequired => false;
        public bool Fingerprint => false;
        public IdempotencyConflictBehavior ConflictBehavior => IdempotencyConflictBehavior.WaitThenReplay;
        public IdempotencyFailureStorage StoreFailures => IdempotencyFailureStorage.None;
        public TimeSpan Retention => TimeSpan.FromHours(24);
        public string? Owner => owner;

        public string Serialize(Result<string> response, JsonSerializerOptions options) {
            return JsonSerializer.Serialize(
                new StoredResult {
                    Ok = response.IsSuccess,
                    Value = response.IsSuccess ? JsonSerializer.SerializeToElement(response.Value, options) : null,
                    Error = response.IsSuccess ? null : response.Error
                },
                options);
        }

        public Result<string> Deserialize(string payload, JsonSerializerOptions options) {
            var stored = JsonSerializer.Deserialize<StoredResult>(payload, options)!;
            if (!stored.Ok)
                return Result<string>.Failure(stored.Error ?? AppError.InternalError);
            var value = stored.Value is { } element ? element.Deserialize<string>(options) : null;
            return Result<string>.Success(value!);
        }
    }

    private sealed class FixedKeyAccessor(string key) : IIdempotencyKeyAccessor {
        public bool TryGetKey([NotNullWhen(true)] out string? resolvedKey) {
            resolvedKey = key;
            return true;
        }
    }

    private sealed class AuthenticatedUser : ICurrentUser {
        public string UserId => "user-1";
        public string? Email => null;
        public IReadOnlyList<string> Roles => [];
        public bool IsAuthenticated => true;

        public bool IsInRole(string role) {
            return false;
        }
    }
}
