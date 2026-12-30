using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Idempotency;
using Elarion.Idempotency.PostgreSql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Elarion.Pipeline;

namespace Elarion.Tests.Idempotency;

/// <summary>
/// End-to-end integration tests for the PostgreSQL idempotency store, written once against the SQL session (ADR-0145),
/// composed with the real unit of work and the idempotency decorator, in both hosts it must work in unchanged: with an
/// EF Core context enlisted in the session and without EF Core. Proves the atomic single-transaction guarantee: the key
/// row commits with the business write, a duplicate never re-runs the handler, and a retry replays the result.
/// </summary>
[Trait("Category", "Integration")]
public sealed class IdempotencyStoreIntegrationTests(PostgreSqlIdempotencyStoreFixture fixture)
    : IClassFixture<PostgreSqlIdempotencyStoreFixture> {
    private static readonly JsonSerializerOptions Json = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string UniqueKey() {
        return $"k-{Guid.NewGuid():N}";
    }

    private static IdempotencyDecorator<DemoCommand, Result<string>> BuildDecorator(
        StoreTestHost host,
        string key,
        IdempotencyConflictBehavior conflict = IdempotencyConflictBehavior.Conflict,
        int handlerDelayMs = 0,
        TimeSpan? retention = null,
        bool fingerprint = false) {
        var scope = host.CreateScope();
        return new IdempotencyDecorator<DemoCommand, Result<string>>(
            new DemoHandler(scope, key, handlerDelayMs),
            scope.UnitOfWork,
            scope.Get<IIdempotencyStore>(),
            new FixedKeyAccessor(key),
            new DemoPolicy(conflict, fingerprint, retention),
            new AuthenticatedUser(),
            Json);
    }

    private static Task<long> CountKeyRowsAsync(StoreTestHost host, string key) {
        return host.ScalarAsync<long>("SELECT count(*) FROM elarion_idempotency_keys WHERE key = $1", key);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task FirstCall_Commits_SecondCall_Replays_WithoutReRunning(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var key = UniqueKey();

        var first = await BuildDecorator(host, key).HandleAsync(new DemoCommand(1), Ct);
        first.IsSuccess.Should().BeTrue();

        // A retry with the same key replays the stored result without a second business write.
        var second = await BuildDecorator(host, key).HandleAsync(new DemoCommand(2), Ct);
        second.IsSuccess.Should().BeTrue();
        second.Value.Should().Be(first.Value);

        (await host.CountBusinessRowsAsync(key)).Should().Be(1);
        (await CountKeyRowsAsync(host, key)).Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task FailedHandler_RollsBackTheKeyWithTheBusinessWrite_SoARetryRunsAgain(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var key = UniqueKey();

        var scope = host.CreateScope();
        var failing = new IdempotencyDecorator<DemoCommand, Result<string>>(
            new DemoHandler(scope, key, 0, fail: true),
            scope.UnitOfWork,
            scope.Get<IIdempotencyStore>(),
            new FixedKeyAccessor(key),
            new DemoPolicy(IdempotencyConflictBehavior.Conflict),
            new AuthenticatedUser(),
            Json);
        (await failing.HandleAsync(new DemoCommand(1), Ct)).IsSuccess.Should().BeFalse();

        (await host.CountBusinessRowsAsync(key)).Should().Be(0);
        (await CountKeyRowsAsync(host, key)).Should().Be(0);

        (await BuildDecorator(host, key).HandleAsync(new DemoCommand(1), Ct)).IsSuccess.Should().BeTrue();
        (await host.CountBusinessRowsAsync(key)).Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task PermanentKey_HasNoExpiry_SurvivesThePurge_AndStillReplays(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var permanent = UniqueKey();
        var expiring = UniqueKey();

        var first = await BuildDecorator(host, permanent, retention: Timeout.InfiniteTimeSpan)
            .HandleAsync(new DemoCommand(1), Ct);
        await BuildDecorator(host, expiring).HandleAsync(new DemoCommand(1), Ct);

        (await host.ScalarAsync<long>(
                "SELECT count(*) FROM elarion_idempotency_keys WHERE key = $1 AND expires_on_utc IS NULL", permanent))
            .Should().Be(1);

        // Purging as if the far future had come removes the expiring key and keeps the permanent one.
        await using (var scope = host.CreateScope()) {
            await scope.Get<IIdempotencyStore>().PurgeCompletedAsync(DateTimeOffset.MaxValue, Ct);
        }

        (await CountKeyRowsAsync(host, expiring)).Should().Be(0);
        (await CountKeyRowsAsync(host, permanent)).Should().Be(1);

        var retry = await BuildDecorator(host, permanent, retention: Timeout.InfiniteTimeSpan)
            .HandleAsync(new DemoCommand(2), Ct);
        retry.Value.Should().Be(first.Value);
        (await host.CountBusinessRowsAsync(permanent)).Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.Sql, false)]
    [InlineData(StoreHost.Sql, true)]
    public async Task ClaimAndCompletion_StoreEveryColumn_AndTheOutcomeOnce(StoreHost kind, bool isFailure) {
        var host = await fixture.GetHostAsync(kind);
        // Every part of the key and the fingerprint differs, so a value bound to the wrong column shows.
        var key = new IdempotencyStoreKey(
            "Demo.Operation", IdempotencyScope.CurrentUser, "owner-hash", UniqueKey());
        await using var scope = host.CreateScope();
        var store = scope.Get<IIdempotencyStore>();

        (await store.TryBeginAsync(key, "fingerprint", IdempotencyConflictBehavior.Conflict, Ct)).Status
            .Should().Be(IdempotencyBeginStatus.Began);
        await store.CompleteAsync(key, "payload", isFailure, TimeSpan.FromHours(2), Ct);
        // A completed key keeps its first outcome.
        await store.CompleteAsync(key, "second", !isFailure, TimeSpan.FromHours(9), Ct);

        var row = await scope.Session.FindAsync(
            IdempotencyKeyRow.ByKey("Demo.Operation", "user", "owner-hash", key.Key), Ct);
        row.Should().NotBeNull();
        row!.Fingerprint.Should().Be("fingerprint");
        row.Completed.Should().BeTrue();
        row.IsFailure.Should().Be(isFailure);
        row.Payload.Should().Be("payload");
        row.Version.Should().Be(2);
        row.CreatedOnUtc.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        row.CompletedOnUtc.Should().BeOnOrAfter(row.CreatedOnUtc);
        (row.ExpiresOnUtc - row.CompletedOnUtc).Should().Be(TimeSpan.FromHours(2));
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ConcurrentDuplicates_ExecuteHandlerExactlyOnce(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var key = UniqueKey();

        // Fire many requests with the same key concurrently; the handler holds its transaction briefly so the
        // losers contend on the unique-constrained key row.
        var tasks = Enumerable.Range(0, 8)
            .Select(i => BuildDecorator(host, key, handlerDelayMs: 150).HandleAsync(new DemoCommand(i), Ct).AsTask())
            .ToArray();
        var results = await Task.WhenAll(tasks);

        // Exactly one winner did the business write; the losers 409'd or replayed — never a second execution.
        (await host.CountBusinessRowsAsync(key)).Should().Be(1);

        results.Count(r => r.IsSuccess).Should().BeGreaterThanOrEqualTo(1);
        results.Where(r => !r.IsSuccess).Should().OnlyContain(r => r.Error.Kind == ErrorKind.Conflict);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task FingerprintMismatch_WhenKeyReusedWithDifferentBody(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var key = UniqueKey();

        var first = await BuildDecorator(host, key, IdempotencyConflictBehavior.Conflict)
            .HandleAsync(new DemoCommand(1), Ct);
        first.IsSuccess.Should().BeTrue();

        // Same key, different request body → fingerprint mismatch (422 → BusinessRule).
        var reused = await BuildDecorator(host, key, fingerprint: true).HandleAsync(new DemoCommand(999), Ct);
        reused.IsSuccess.Should().BeFalse();
        reused.Error.Kind.Should().Be(ErrorKind.BusinessRule);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, IdempotencyConflictBehavior.Conflict)]
    [InlineData(StoreHost.EntityFrameworkCore, IdempotencyConflictBehavior.WaitThenReplay)]
    [InlineData(StoreHost.Sql, IdempotencyConflictBehavior.Conflict)]
    [InlineData(StoreHost.Sql, IdempotencyConflictBehavior.WaitThenReplay)]
    public async Task BusinessStatements_RunAtTheSessionDefaultLockTimeout_NotTheClaimTimeout(
        StoreHost kind, IdempotencyConflictBehavior conflict) {
        var host = await fixture.GetHostAsync(kind);
        var key = UniqueKey();

        // The session default the business phase must revert to (a fresh connection, no SET LOCAL applied).
        var sessionDefault = await host.ScalarAsync<string>("SELECT current_setting('lock_timeout')");

        var scope = host.CreateScope();
        var handler = new LockTimeoutProbeHandler(scope);
        var decorator = new IdempotencyDecorator<DemoCommand, Result<string>>(
            handler,
            scope.UnitOfWork,
            scope.Get<IIdempotencyStore>(),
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

    [Theory]
    [InlineData(IdempotencyConflictBehavior.Conflict)]
    [InlineData(IdempotencyConflictBehavior.WaitThenReplay)]
    public async Task ACommandWithAKey_ClaimsItAndGivesUpTheClaimsTimeout_InOneRoundTrip(IdempotencyConflictBehavior conflict) {
        var trips = new RoundTrips();
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql, trips.AddTo);
        // The first one has what a host does once.
        (await BuildDecorator(host, UniqueKey(), conflict: conflict).HandleAsync(new DemoCommand(1), Ct)).IsSuccess.Should().BeTrue();
        trips.Clear();

        (await BuildDecorator(host, UniqueKey(), conflict: conflict).HandleAsync(new DemoCommand(1), Ct)).IsSuccess.Should().BeTrue();

        // The claim with its timeout, the handler's row and the result.
        trips.Sent.Should().HaveCount(3, string.Join("\n", trips.Sent));
        trips.Committed.Should().ContainSingle();
    }

    private sealed class LockTimeoutProbeHandler(StoreTestScope scope) : IHandler<DemoCommand, Result<string>> {
        public string? ObservedLockTimeout { get; private set; }

        public async ValueTask<Result<string>> HandleAsync(DemoCommand request, CancellationToken ct) {
            ObservedLockTimeout = await scope.CurrentLockTimeoutAsync(ct);
            return Result<string>.Success("ok");
        }
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Inbox_ConsumerScope_DedupsPerConsumer_AndFansOutAcrossConsumers(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        // The inbox shape (ADR-0022): the key is the delivered message id; two consumers of the same event each
        // claim their own (consumer, message) row, while a redelivery to the same consumer replays.
        var messageId = UniqueKey();

        var firstDelivery = await BuildInboxDecorator(host, messageId, "App.SendInvoiceEmail")
            .HandleAsync(new DemoCommand(1), Ct);
        firstDelivery.IsSuccess.Should().BeTrue();

        // The sibling consumer of the same message is NOT blocked by the first consumer's claim.
        var siblingConsumer = await BuildInboxDecorator(host, messageId, "App.UpdateStatistics")
            .HandleAsync(new DemoCommand(1), Ct);
        siblingConsumer.IsSuccess.Should().BeTrue();

        // A redelivery to the first consumer replays without re-running its effect.
        var redelivery = await BuildInboxDecorator(host, messageId, "App.SendInvoiceEmail")
            .HandleAsync(new DemoCommand(1), Ct);
        redelivery.IsSuccess.Should().BeTrue();

        // Two business writes (one per consumer), not three — the redelivery was absorbed.
        (await host.CountBusinessRowsAsync(messageId)).Should().Be(2);
        // The rows are namespaced under the "consumer" scope discriminator with per-consumer owners.
        (await host.ScalarAsync<string>(
                "SELECT string_agg(scope || ':' || owner, ',' ORDER BY owner) FROM elarion_idempotency_keys WHERE key = $1",
                messageId))
            .Should().Be("consumer:App.SendInvoiceEmail,consumer:App.UpdateStatistics");
    }

    private static IdempotencyDecorator<DemoCommand, Result<string>> BuildInboxDecorator(
        StoreTestHost host, string messageId, string owner) {
        var scope = host.CreateScope();
        return new IdempotencyDecorator<DemoCommand, Result<string>>(
            new DemoHandler(scope, messageId, 0),
            scope.UnitOfWork,
            scope.Get<IIdempotencyStore>(),
            new FixedKeyAccessor(messageId),
            new InboxPolicy(owner),
            null,
            Json);
    }

    private sealed record DemoCommand(int Id) : ICommand;

    // Writes the business row as the host's handlers do: through the EF Core context or through the session.
    private sealed class DemoHandler(StoreTestScope scope, string key, int delayMs, bool fail = false)
        : IHandler<DemoCommand, Result<string>> {
        public async ValueTask<Result<string>> HandleAsync(DemoCommand request, CancellationToken ct) {
            await scope.WriteBusinessRowAsync(key, ct);
            if (delayMs > 0) await Task.Delay(delayMs, ct);

            return fail
                ? Result<string>.Failure(AppError.BusinessRule("The demo handler failed.", "demo.failed"))
                : Result<string>.Success($"receipt:{key}");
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

/// <summary>The idempotency store fixture: the PostgreSQL store on the SQL session.</summary>
public sealed class PostgreSqlIdempotencyStoreFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddElarionPostgreSqlIdempotency();
    }
}
