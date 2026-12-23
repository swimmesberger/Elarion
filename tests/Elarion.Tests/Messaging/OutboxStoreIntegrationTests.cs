using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.Messaging.Outbox;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Messaging;

/// <summary>
/// The outbox store, written once against the SQL session (ADR-0145), against PostgreSQL in both hosts it must work in
/// unchanged: with an EF Core context enlisted in the session and without EF Core. Its table was created by the
/// outbox's migration stream.
/// </summary>
[Trait("Category", "Integration")]
public sealed class OutboxStoreIntegrationTests(PostgreSqlOutboxStoreFixture fixture)
    : IClassFixture<PostgreSqlOutboxStoreFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OutboxMessage NewMessage(string? targetRole = null, DateTimeOffset? processedOnUtc = null) {
        var id = Guid.CreateVersion7();
        return new OutboxMessage {
            Id = id,
            MessageId = id,
            OccurredOnUtc = DateTimeOffset.UtcNow,
            EventType = "Test.Event",
            Payload = "{}",
            CorrelationId = Guid.CreateVersion7(),
            TargetRole = targetRole,
            ProcessedOnUtc = processedOnUtc
        };
    }

    // Tests on a shared host leave rows behind for the next, and a claim takes every eligible row of the table, so they
    // assert on their own row; a test that needs the whole table to itself builds a host of its own.
    private static async Task<OutboxMessage> SeedAsync(StoreScope scope, string? targetRole = null,
        DateTimeOffset? processedOnUtc = null) {
        var message = NewMessage(targetRole, processedOnUtc);
        await scope.Get<IOutboxStore>().AppendAsync(message, Ct);
        return message;
    }

    private static async Task<OutboxMessage?> LoadAsync(StoreTestHost host, Guid id) {
        await using var scope = host.CreateScope();
        return await scope.Session.FindAsync(OutboxMessage.ByKey(id), Ct);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Append_InTheUnitOfWork_CommitsWithTheBusinessWrite(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var tag = Guid.NewGuid().ToString("N");

        await using var scope = host.CreateScope();
        OutboxMessage message;
        await using (var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            await scope.WriteBusinessRowAsync(tag, Ct);
            message = await SeedAsync(scope);
            await transaction.CommitAsync(Ct);
        }

        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
        var row = await LoadAsync(host, message.Id);
        row.Should().NotBeNull();
        row!.Should().BeEquivalentTo(message, options => options.Excluding(m => m.OccurredOnUtc));
        row.OccurredOnUtc.Should().BeCloseTo(message.OccurredOnUtc, TimeSpan.FromMilliseconds(1));
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Append_InARolledBackUnitOfWork_IsDiscardedWithTheBusinessWrite(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var tag = Guid.NewGuid().ToString("N");

        await using var scope = host.CreateScope();
        OutboxMessage message;
        await using (var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            await scope.WriteBusinessRowAsync(tag, Ct);
            message = await SeedAsync(scope);
            await transaction.RollbackAsync(Ct);
        }

        (await host.CountBusinessRowsAsync(tag)).Should().Be(0);
        (await LoadAsync(host, message.Id)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Publish_ThroughTheBus_WritesTheRowInTheUnitOfWork(StoreHost kind) {
        await using var host = await fixture.CreateHostAsync(kind, services => {
            services.ConfigureElarionJson(options => options.EnableReflectionFallback = true);
            services.AddSingleton(new EventSubscriptionDescriptor {
                ConsumerId = "Tests.Consumer",
                EventType = typeof(OutboxStoreTestEvent),
                Plane = EventPlane.Integration,
                ServiceType = typeof(OutboxStoreIntegrationTests),
                InvokeAsync = static (_, _, _, _) => ValueTask.CompletedTask
            });
        });

        await using (var scope = host.CreateScope()) {
            await using var transaction = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<IIntegrationEventBus>().PublishAsync(new OutboxStoreTestEvent(42), Ct);
            await transaction.CommitAsync(Ct);
        }

        (await host.ScalarAsync<string>("SELECT payload FROM elarion_outbox_messages"))
            .Should().Contain("42");
        (await host.ScalarAsync<string>("SELECT event_type FROM elarion_outbox_messages"))
            .Should().Be(typeof(OutboxStoreTestEvent).FullName);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task MarkProcessed_WithWrongLockToken_IsNoOp(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IOutboxStore>();
        var delivery = await SeedAsync(scope, $"role-{Guid.NewGuid():N}");
        string[] roles = [delivery.TargetRole!];

        var lockId = Guid.NewGuid();
        var claimed = await store.ClaimPendingAsync(lockId, DateTimeOffset.UtcNow.AddMinutes(2), 10, roles, Ct);
        claimed.Select(message => message.Id).Should().Contain(delivery.Id);

        (await store.MarkProcessedAsync(delivery.Id, Guid.NewGuid(), DateTimeOffset.UtcNow, Ct)).Should().BeFalse();
        var row = await LoadAsync(host, delivery.Id);
        row!.ProcessedOnUtc.Should().BeNull();
        row.LockId.Should().Be(lockId);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task StaleWorker_CannotWipe_NewOwnersLease(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IOutboxStore>();
        var delivery = await SeedAsync(scope, $"role-{Guid.NewGuid():N}");
        string[] roles = [delivery.TargetRole!];

        var lockA = Guid.NewGuid();
        await store.ClaimPendingAsync(lockA, DateTimeOffset.UtcNow.AddSeconds(-1), 10, roles, Ct);
        var lockB = Guid.NewGuid();
        (await store.ClaimPendingAsync(lockB, DateTimeOffset.UtcNow.AddMinutes(2), 10, roles, Ct))
            .Select(message => message.Id).Should().Contain(delivery.Id);

        (await store.MarkFailedAsync(delivery.Id, lockA, "stale", DateTimeOffset.UtcNow, Ct)).Should().BeFalse();
        (await store.MarkProcessedAsync(delivery.Id, lockA, DateTimeOffset.UtcNow, Ct)).Should().BeFalse();
        (await LoadAsync(host, delivery.Id))!.LockId.Should().Be(lockB);

        (await store.MarkProcessedAsync(delivery.Id, lockB, DateTimeOffset.UtcNow, Ct)).Should().BeTrue();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ReleaseClaim_WithCurrentLockToken_MakesDeliveryImmediatelyClaimable(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IOutboxStore>();
        var delivery = await SeedAsync(scope, $"role-{Guid.NewGuid():N}");
        string[] roles = [delivery.TargetRole!];

        var firstLock = Guid.NewGuid();
        await store.ClaimPendingAsync(firstLock, DateTimeOffset.UtcNow.AddMinutes(2), 10, roles, Ct);

        (await store.ReleaseClaimAsync(delivery.Id, firstLock, Ct)).Should().BeTrue();
        var row = await LoadAsync(host, delivery.Id);
        row!.LockId.Should().BeNull();
        row.LockedUntilUtc.Should().BeNull();
        row.Attempts.Should().Be(0);

        var secondLock = Guid.NewGuid();
        (await store.ClaimPendingAsync(secondLock, DateTimeOffset.UtcNow.AddMinutes(2), 10, roles, Ct))
            .Select(message => message.Id).Should().Contain(delivery.Id);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task MarkFailed_SetsVisibilityTimeout_ExcludingFromNextClaim(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IOutboxStore>();
        var delivery = await SeedAsync(scope, $"role-{Guid.NewGuid():N}");
        string[] roles = [delivery.TargetRole!];

        var lockId = Guid.NewGuid();
        await store.ClaimPendingAsync(lockId, DateTimeOffset.UtcNow.AddMinutes(2), 10, roles, Ct);
        var retryAfter = DateTimeOffset.UtcNow.AddMinutes(10);
        (await store.MarkFailedAsync(delivery.Id, lockId, "boom", retryAfter, Ct)).Should().BeTrue();
        (await store.ClaimPendingAsync(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(2), 10, roles, Ct))
            .Should().NotContain(message => message.Id == delivery.Id);

        var row = await LoadAsync(host, delivery.Id);
        row!.Attempts.Should().Be(1);
        row.Error.Should().Be("boom");
        row.LockId.Should().BeNull();
        row.LockedUntilUtc.Should().BeCloseTo(retryAfter, TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task MarkPermanentlyFailed_MakesDeliveryUnclaimable(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IOutboxStore>();
        var maxAttempts = scope.Get<OutboxOptions>().MaxDeliveryAttempts;
        var delivery = await SeedAsync(scope, $"role-{Guid.NewGuid():N}");
        string[] roles = [delivery.TargetRole!];

        var lockId = Guid.NewGuid();
        await store.ClaimPendingAsync(lockId, DateTimeOffset.UtcNow.AddMinutes(2), 10, roles, Ct);
        (await store.MarkPermanentlyFailedAsync(delivery.Id, lockId, "unresolvable", Ct)).Should().BeTrue();
        (await store.ClaimPendingAsync(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(2), 10, roles, Ct))
            .Should().NotContain(message => message.Id == delivery.Id);

        var row = await LoadAsync(host, delivery.Id);
        row!.Attempts.Should().Be(maxAttempts);
        row.Error.Should().Be("unresolvable");
        row.LockId.Should().BeNull();
        row.LockedUntilUtc.Should().BeNull();
        row.ProcessedOnUtc.Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task MarkProcessed_AfterAFailedAttempt_StoresTheTime_AndClearsTheErrorAndTheLease(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IOutboxStore>();
        var delivery = await SeedAsync(scope, $"role-{Guid.NewGuid():N}");
        string[] roles = [delivery.TargetRole!];

        var failedLock = Guid.NewGuid();
        await store.ClaimPendingAsync(failedLock, DateTimeOffset.UtcNow.AddMinutes(2), 10, roles, Ct);
        (await store.MarkFailedAsync(delivery.Id, failedLock, "boom", DateTimeOffset.UtcNow.AddMinutes(-1), Ct))
            .Should().BeTrue();
        var lockId = Guid.NewGuid();
        await store.ClaimPendingAsync(lockId, DateTimeOffset.UtcNow.AddMinutes(2), 10, roles, Ct);
        var processedOnUtc = DateTimeOffset.UtcNow.AddSeconds(-30);

        (await store.MarkProcessedAsync(delivery.Id, lockId, processedOnUtc, Ct)).Should().BeTrue();

        var row = await LoadAsync(host, delivery.Id);
        row!.ProcessedOnUtc.Should().BeCloseTo(processedOnUtc, TimeSpan.FromMilliseconds(1));
        row.Attempts.Should().Be(1);
        row.Error.Should().BeNull();
        row.LockId.Should().BeNull();
        row.LockedUntilUtc.Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task RoleBoundDelivery_IsClaimedOnlyByRoleHolder(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IOutboxStore>();
        var role = $"actors:{Guid.NewGuid():N}";
        var delivery = await SeedAsync(scope, role);

        (await store.ClaimPendingAsync(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(2), 10, [], Ct))
            .Should().NotContain(message => message.Id == delivery.Id);
        (await store.ClaimPendingAsync(
                Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(2), 10, [role + "-other"], Ct))
            .Should().NotContain(message => message.Id == delivery.Id);
        (await store.ClaimPendingAsync(
                Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(2), 10, [role], Ct))
            .Select(message => message.Id).Should().Contain(delivery.Id);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ConcurrentClaimers_NeverClaimTheSameRow(StoreHost kind) {
        // A host of its own: every pending row in its table belongs to this test.
        await using var host = await fixture.CreateHostAsync(kind);
        await using (var seed = host.CreateScope()) {
            for (var i = 0; i < 40; i++) await SeedAsync(seed);
        }

        // Four workers claim batches at once; SKIP LOCKED hands each a disjoint set and none waits on another.
        var claims = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ => {
            await using var scope = host.CreateScope();
            return await scope.Get<IOutboxStore>()
                .ClaimPendingAsync(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(2), 15, [], Ct);
        }));

        var ids = claims.SelectMany(batch => batch.Select(message => message.Id)).ToList();
        ids.Should().OnlyHaveUniqueItems();
        ids.Should().HaveCount(40);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Claim_ReturnsRowsInOccurrenceOrder_UpToTheBatchSize(StoreHost kind) {
        await using var host = await fixture.CreateHostAsync(kind);
        var start = DateTimeOffset.UtcNow.AddMinutes(-10);
        var appended = new List<OutboxMessage>();
        await using (var seed = host.CreateScope()) {
            // Appended out of order; the claim orders by occurrence.
            foreach (var offset in new[] { 3, 1, 4, 0, 2 }) {
                var message = NewMessage() with { OccurredOnUtc = start.AddSeconds(offset) };
                await seed.Get<IOutboxStore>().AppendAsync(message, Ct);
                appended.Add(message);
            }
        }

        await using var scope = host.CreateScope();
        var claimed = await scope.Get<IOutboxStore>()
            .ClaimPendingAsync(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(2), 3, [], Ct);

        claimed.Select(message => message.Id).Should().Equal(
            appended.OrderBy(message => message.OccurredOnUtc).Take(3).Select(message => message.Id));
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Claim_OverALargeBacklog_ScansTheDueIndexInQueueOrder_WithoutSorting(StoreHost kind) {
        // A host of its own: a backlog large enough that, without an index in queue order, the planner reads and sorts
        // every pending row; a quarter of them are bound to one of three roles.
        await using var host = await fixture.CreateHostAsync(kind);
        await using (var connection = new NpgsqlConnection(host.ConnectionString)) {
            await connection.OpenAsync(Ct);
            await using var seed = new NpgsqlCommand(
                """
                INSERT INTO elarion_outbox_messages
                    (id, message_id, occurred_on_utc, event_type, payload, correlation_id, target_role, attempts)
                SELECT gen_random_uuid(), gen_random_uuid(), now() - make_interval(secs => i), 'Test.Event', '{}',
                       gen_random_uuid(), CASE WHEN i % 4 = 0 THEN 'role-' || (i % 3) END, 0
                FROM generate_series(1, 20000) AS i;
                ANALYZE elarion_outbox_messages;
                """,
                connection);
            await seed.ExecuteNonQueryAsync(Ct);
        }

        // The plans of the statements the store sends, as auto_explain reports them to the client: the claim is
        // explained through the real code path, with the parameters it binds, rather than a copy of its text.
        await using var scope = host.CreateScope();
        var session = (await scope.Session.GetConnectionAsync(Ct)).Should().BeOfType<NpgsqlConnection>().Subject;
        var plans = new List<string>();
        session.Notice += (_, args) => plans.Add(args.Notice.MessageText);
        await using (var explain = new NpgsqlCommand(
                         """
                         LOAD 'auto_explain';
                         SET auto_explain.log_min_duration = 0;
                         SET auto_explain.log_format = json;
                         SET auto_explain.log_level = notice;
                         """,
                         session)) {
            await explain.ExecuteNonQueryAsync(Ct);
        }

        var store = scope.Get<IOutboxStore>();
        // Both forms of the role filter: no role held, and a held role beside the unbound rows.
        string[][] roleForms = [[], ["role-1"]];
        foreach (var heldRoles in roleForms) {
            plans.Clear();
            (await store.ClaimPendingAsync(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(2), 10, heldRoles, Ct))
                .Should().HaveCount(10);

            var nodes = PlanNodes(plans.Should().ContainSingle(plan => plan.Contains("SKIP LOCKED")).Subject).ToList();
            var form = heldRoles.Length == 0 ? "the claim without a held role" : "the claim with held roles";
            nodes.Should().NotContain(node => node.NodeType.Contains("Sort"), form);
            nodes.Should().Contain(
                node => node.NodeType == "Index Scan" && node.IndexName == "ix_elarion_outbox_messages_due", form);
        }
    }

    // Every node of an auto_explain JSON plan ("duration: … plan:" and the document), depth first.
    private static IEnumerable<(string NodeType, string? IndexName)> PlanNodes(string notice) {
        using var document = JsonDocument.Parse(notice[notice.IndexOf('{')..]);
        var pending = new Stack<JsonElement>([document.RootElement.GetProperty("Plan").Clone()]);
        while (pending.TryPop(out var node)) {
            yield return (node.GetProperty("Node Type").GetString()!,
                node.TryGetProperty("Index Name", out var index) ? index.GetString() : null);
            if (node.TryGetProperty("Plans", out var children))
                foreach (var child in children.EnumerateArray()) pending.Push(child);
        }
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task PurgeProcessed_DeletesOnlyOldCompletedTargetGroups(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var cutoff = DateTimeOffset.UtcNow.AddHours(-1);
        var eligible = await SeedAsync(scope, processedOnUtc: cutoff.AddMinutes(-1));
        var retained = await SeedAsync(scope, processedOnUtc: cutoff.AddMinutes(1));
        var pending = await SeedAsync(scope);

        (await scope.Get<IOutboxStore>().PurgeProcessedAsync(cutoff, Ct)).Should().BeGreaterThanOrEqualTo(1);

        (await LoadAsync(host, eligible.Id)).Should().BeNull();
        (await LoadAsync(host, retained.Id)).Should().NotBeNull();
        (await LoadAsync(host, pending.Id)).Should().NotBeNull();
    }
}

/// <summary>The outbox store fixture: the outbox registered without its delivery worker.</summary>
public sealed class PostgreSqlOutboxStoreFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddElarionOutbox(options => options.RunDeliveryWorker = false);
    }
}

public sealed record OutboxStoreTestEvent(int Value) : IIntegrationEvent;
