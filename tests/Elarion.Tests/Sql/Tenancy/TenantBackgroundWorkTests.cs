using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Auditing.PostgreSql;
using Elarion.Idempotency.PostgreSql;
using Elarion.Messaging.Outbox;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Messaging;
using Elarion.Tests.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// The framework's background work under a store per tenant (ADR-0164, spec 0033): the loop across stores visits every
/// tenant store the node serves, with scopes inside the tenant; the outbox delivers each tenant's messages inside it,
/// the purges run in every store, a tenant that fails does not stop the others, and a host with one database has no
/// loop and runs its work once.
/// </summary>
public sealed class TenantBackgroundWorkTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _catalog = fixture.CreateConnectionString();
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "elarion_tenant_work_" + Guid.CreateVersion7().ToString("N"));

    private TenantHost Host(Action<IServiceCollection>? more = null) {
        return TenantHost.Create(services => {
            services.AddElarionSqliteTenantStores(_catalog, _directory);
            services.AddLogging();
            more?.Invoke(services);
        });
    }

    private async Task<TenantHost> TwoTenantsAsync(Action<IServiceCollection>? more = null) {
        var host = Host(more);
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await host.Stores.ProvisionAsync("globex", cancellationToken: Ct);
        return host;
    }

    [Fact]
    public async Task TheLoopAcrossStoresVisitsEveryTenantThisNodeServesWithScopesInsideIt() {
        await using var host = Host();
        await host.MigrateAsync(Ct);
        foreach (var id in new[] { "a", "b", "c" })
            await host.Stores.ProvisionAsync(id, cancellationToken: Ct);
        await host.Stores.SuspendAsync("c", Ct);
        var seen = new ConcurrentBag<(string Tenant, string? First, string? Second)>();

        var results = await host.Services.GetRequiredService<IStoreLoop>().ForEachStoreAsync(async (scopes, token) => {
            // Two scopes of one store, as the outbox opens one to claim and one per message: both inside the tenant.
            await using var first = scopes.CreateAsyncScope();
            await using var second = scopes.CreateAsyncScope();
            var tenant = first.ServiceProvider.GetRequiredService<ITenantContext>().TenantId!;
            await first.ServiceProvider.GetRequiredService<ISqlSession>()
                .ExecuteAsync($"INSERT INTO contacts (id, name) VALUES ({"work-" + tenant}, 'x')", token);
            seen.Add((tenant, first.ServiceProvider.GetRequiredService<ITenantContext>().TenantId,
                second.ServiceProvider.GetRequiredService<ITenantContext>().TenantId));
        }, Ct);

        results.Select(r => r.TenantId).Should().BeEquivalentTo("a", "b");
        results.Should().OnlyContain(r => r.Succeeded);
        seen.Should().OnlyContain(s => s.First == s.Tenant && s.Second == s.Tenant);
        (await host.ContactsAsync("a", Ct)).Should().Equal("owner", "work-a");
        (await host.ContactsAsync("b", Ct)).Should().Equal("owner", "work-b");
    }

    [Fact]
    public async Task TheOutboxDeliversEachTenantsMessagesInsideThatTenant() {
        await using var host = await TwoTenantsAsync(services =>
            services.AddScoped<IOutboxStore, SqliteTestOutboxStore>());
        await SqliteTestOutboxStore.CreateAsync(host, "acme", Ct);
        await SqliteTestOutboxStore.CreateAsync(host, "globex", Ct);
        await SqliteTestOutboxStore.AppendAsync(host, "acme", new OutboxTestEvent(1, "wile"), Ct);
        await SqliteTestOutboxStore.AppendAsync(host, "globex", new OutboxTestEvent(2, "hank"), Ct);
        var consumed = new ConcurrentBag<(string? Tenant, string Name)>();

        await using (var worker = await StartOutboxAsync(host, consumed)) {
            // A message is marked processed after its consumer ran, so the worker stops once both marks are written.
            await WaitUntilAsync(async () => consumed.Count >= 2
                                             && await SqliteTestOutboxStore.PendingAsync(host, "acme", Ct) == 0
                                             && await SqliteTestOutboxStore.PendingAsync(host, "globex", Ct) == 0);
        }

        consumed.Should().BeEquivalentTo([("acme", "wile"), ("globex", "hank")]);
        // The consumer's writes went to the store the event was published in.
        (await host.ContactsAsync("acme", Ct)).Should().Equal("event-wile", "owner");
        (await host.ContactsAsync("globex", Ct)).Should().Equal("event-hank", "owner");
        (await SqliteTestOutboxStore.PendingAsync(host, "acme", Ct)).Should().Be(0);
        (await SqliteTestOutboxStore.PendingAsync(host, "globex", Ct)).Should().Be(0);
    }

    [Fact]
    public async Task ATenantWhoseOutboxFailsDoesNotStopTheOthers() {
        var logs = new CapturingLoggerProvider();
        await using var host = await TwoTenantsAsync(services => {
            services.AddScoped<IOutboxStore, SqliteTestOutboxStore>();
            services.AddLogging(logging => logging.AddProvider(logs));
        });
        // Globex's store has no outbox table: its every claim fails.
        await SqliteTestOutboxStore.CreateAsync(host, "acme", Ct);
        await SqliteTestOutboxStore.AppendAsync(host, "acme", new OutboxTestEvent(1, "wile"), Ct);
        var consumed = new ConcurrentBag<(string? Tenant, string Name)>();

        await using (var worker = await StartOutboxAsync(host, consumed)) {
            await WaitUntilAsync(() => consumed.Count >= 1 && logs.Errors.Any(e => e.Contains("globex")));
        }

        consumed.Should().ContainSingle().Which.Should().Be(("acme", "wile"));
        logs.Errors.Should().Contain(e => e.Contains("Outbox delivery cycle failed in the store of tenant globex"));
        logs.Errors.Should().NotContain(e => e.Contains("acme"));
    }

    [Fact]
    public async Task TheAuditRetentionPurgeRunsInEveryTenantsStore() {
        await using var host = await TwoTenantsAsync();
        var now = DateTimeOffset.UtcNow;
        foreach (var tenant in new[] { "acme", "globex" }) {
            await using var scope = host.Enter(tenant);
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            await session.ExecuteAsync($"CREATE TABLE {AuditLogRow.Table} (id TEXT PRIMARY KEY, occurred_at_utc TEXT)",
                Ct);
            await session.ExecuteAsync(
                $"INSERT INTO {AuditLogRow.Table} (id, occurred_at_utc) VALUES ('old', {now.AddDays(-40)})", Ct);
            await session.ExecuteAsync(
                $"INSERT INTO {AuditLogRow.Table} (id, occurred_at_utc) VALUES ('new', {now.AddDays(-1)})", Ct);
        }

        var service = new AuditRetentionService(
            host.Services.GetRequiredService<IServiceScopeFactory>(),
            new AuditRetentionOptions { RetainFor = TimeSpan.FromDays(30), PollingInterval = TimeSpan.FromHours(1) },
            TimeProvider.System,
            new CapturingLoggerProvider().CreateLogger<AuditRetentionService>(),
            host.Services.GetRequiredService<IStoreLoop>());
        await service.StartAsync(Ct);
        await WaitUntilAsync(async () =>
            await AuditIdsAsync(host, "acme") is ["new"] && await AuditIdsAsync(host, "globex") is ["new"]);
        await service.StopAsync(Ct);
    }

    [Fact]
    public async Task TheIdempotencyPurgeTheHostRegistersRunsInEveryTenantsStore() {
        var store = new RecordingIdempotencyStore();
        await using var host = await TwoTenantsAsync(services => {
            services.AddScoped<IIdempotencyStore>(sp => store.In(sp.GetService<ITenantContext>()));
            services.AddSingleton(new IdempotencyPurgeOptions { PollingInterval = TimeSpan.FromHours(1) });
            services.AddHostedService<IdempotencyKeyPurgeService>();
        });
        var worker = host.Services.GetServices<IHostedService>().OfType<IdempotencyKeyPurgeService>().Single();

        await worker.StartAsync(Ct);
        await WaitUntilAsync(() => store.PurgedIn.Count >= 2);
        await worker.StopAsync(Ct);

        store.PurgedIn.Should().BeEquivalentTo("acme", "globex");
    }

    [Fact]
    public async Task AHostWithOneDatabaseHasNoLoopAndRunsItsWorkOnceOnItsOwnScopes() {
        var store = new RecordingIdempotencyStore();
        var services = new ServiceCollection();
        services.AddElarionSqlite(_catalog);
        services.AddLogging();
        services.AddScoped<IIdempotencyStore>(sp => store.In(sp.GetService<ITenantContext>()));
        services.AddSingleton(new IdempotencyPurgeOptions { PollingInterval = TimeSpan.FromHours(1) });
        services.AddSingleton(TimeProvider.System);
        services.AddHostedService<IdempotencyKeyPurgeService>();
        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetServices<IHostedService>().OfType<IdempotencyKeyPurgeService>().Single();

        await worker.StartAsync(Ct);
        await WaitUntilAsync(() => store.PurgedIn.Count >= 1);
        await worker.StopAsync(Ct);

        provider.GetService<IStoreLoop>().Should().BeNull();
        store.PurgedIn.Should().Equal("(none)");
    }

    [Fact]
    public async Task AnInstanceForOneTenantHasNoLoop() {
        await using var host = Host(services => { });
        await using var single = TenantHost.Create(services =>
            services.AddElarionSqliteTenantStores(fixture.CreateConnectionString(), _directory,
                options => options.Tenant = "acme"));

        host.Services.GetService<IStoreLoop>().Should().NotBeNull();
        single.Services.GetService<IStoreLoop>().Should().BeNull();
    }

    private async Task<OutboxWorker> StartOutboxAsync(TenantHost host,
        ConcurrentBag<(string? Tenant, string Name)> consumed) {
        var options = new OutboxOptions { PollingInterval = TimeSpan.FromMilliseconds(20) };
        var dispatcher = new OutboxEventDispatcher(
            new OutboxConsumerCatalog([
                new EventSubscriptionDescriptor {
                    ConsumerId = "consumer",
                    EventType = typeof(OutboxTestEvent),
                    Plane = EventPlane.Integration,
                    ServiceType = typeof(object),
                    InvokeAsync = async (services, @event, _, token) => {
                        var name = ((OutboxTestEvent)@event).Name;
                        await services.GetRequiredService<ISqlSession>()
                            .ExecuteAsync($"INSERT INTO contacts (id, name) VALUES ({"event-" + name}, {name})", token);
                        consumed.Add((services.GetRequiredService<ITenantContext>().TenantId, name));
                    }
                }
            ]),
            options,
            OutboxTestJson.Instance,
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger<OutboxEventDispatcher>());
        var service = new OutboxDeliveryService(
            host.Services.GetRequiredService<IServiceScopeFactory>(),
            dispatcher,
            options,
            TimeProvider.System,
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger<OutboxDeliveryService>(),
            host.Services.GetRequiredService<IStoreLoop>());
        await service.StartAsync(Ct);
        return new OutboxWorker(service);
    }

    private static async Task<List<string>> AuditIdsAsync(TenantHost host, string tenantId) {
        await using var scope = host.Enter(tenantId);
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var connection = await session.GetConnectionAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT id FROM {AuditLogRow.Table} ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var ids = new List<string>();
        while (await reader.ReadAsync(Ct)) ids.Add(reader.GetString(0));
        return ids;
    }

    private static Task WaitUntilAsync(Func<bool> condition) {
        return WaitUntilAsync(() => Task.FromResult(condition()));
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition) {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!await condition()) {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The background work did not finish in time.");
            await Task.Delay(20, Ct);
        }
    }

    private sealed class OutboxWorker(OutboxDeliveryService service) : IAsyncDisposable {
        public async ValueTask DisposeAsync() {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
        }
    }

    /// <summary>
    /// An outbox of the test's own on the scope's SQL session, for SQLite: the shipped store's claim is PostgreSQL's. It
    /// shows which store a scope of the worker reaches.
    /// </summary>
    private sealed class SqliteTestOutboxStore(ISqlSession session) : IOutboxStore {
        public static async Task CreateAsync(TenantHost host, string tenantId, CancellationToken ct) {
            await using var scope = host.Enter(tenantId);
            await scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync(
                $"CREATE TABLE test_outbox (id TEXT PRIMARY KEY, payload TEXT NOT NULL, processed INTEGER NOT NULL)", ct);
        }

        public static async Task AppendAsync(TenantHost host, string tenantId, OutboxTestEvent @event,
            CancellationToken ct) {
            await using var scope = host.Enter(tenantId);
            var payload = JsonSerializer.Serialize(@event, OutboxTestJson.Instance.Options);
            await scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync(
                $"INSERT INTO test_outbox (id, payload, processed) VALUES ({Guid.CreateVersion7().ToString()}, {payload}, 0)",
                ct);
        }

        public static async Task<long> PendingAsync(TenantHost host, string tenantId, CancellationToken ct) {
            await using var scope = host.Enter(tenantId);
            var connection = await scope.ServiceProvider.GetRequiredService<ISqlSession>().GetConnectionAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM test_outbox WHERE processed = 0";
            return (long)(await command.ExecuteScalarAsync(ct))!;
        }

        public ValueTask AppendAsync(OutboxMessage message, CancellationToken ct) {
            throw new NotSupportedException();
        }

        public async ValueTask<IReadOnlyList<OutboxMessage>> ClaimPendingAsync(Guid lockId, DateTimeOffset leaseUntil,
            int batchSize, IReadOnlyCollection<string> heldRoles, CancellationToken ct) {
            var connection = await session.GetConnectionAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT id, payload FROM test_outbox WHERE processed = 0";
            await using var reader = await command.ExecuteReaderAsync(ct);
            var claimed = new List<OutboxMessage>();
            while (await reader.ReadAsync(ct)) {
                var id = Guid.Parse(reader.GetString(0));
                claimed.Add(new OutboxMessage {
                    Id = id,
                    MessageId = id,
                    OccurredOnUtc = DateTimeOffset.UnixEpoch,
                    EventType = typeof(OutboxTestEvent).FullName!,
                    Payload = reader.GetString(1),
                    CorrelationId = id
                });
            }

            return claimed;
        }

        public ValueTask<bool> ReleaseClaimAsync(Guid groupId, Guid lockId, CancellationToken ct) {
            return ValueTask.FromResult(true);
        }

        public async ValueTask<bool> MarkProcessedAsync(Guid groupId, Guid lockId, DateTimeOffset processedOnUtc,
            CancellationToken ct) {
            await session.ExecuteAsync($"UPDATE test_outbox SET processed = 1 WHERE id = {groupId.ToString()}", ct);
            return true;
        }

        public ValueTask<bool> MarkFailedAsync(Guid groupId, Guid lockId, string error, DateTimeOffset retryVisibleAfterUtc,
            CancellationToken ct) {
            return ValueTask.FromResult(true);
        }

        public ValueTask<bool> MarkPermanentlyFailedAsync(Guid groupId, Guid lockId, string error, CancellationToken ct) {
            return ValueTask.FromResult(true);
        }

        public ValueTask<int> PurgeProcessedAsync(DateTimeOffset olderThanUtc, CancellationToken ct) {
            return ValueTask.FromResult(0);
        }
    }

    /// <summary>An idempotency store that records the tenant of each scope its purge ran in.</summary>
    private sealed class RecordingIdempotencyStore {
        public ConcurrentQueue<string> PurgedIn { get; } = new();

        public IIdempotencyStore In(ITenantContext? tenant) {
            return new Scoped(this, tenant);
        }

        private sealed class Scoped(RecordingIdempotencyStore owner, ITenantContext? tenant) : IIdempotencyStore {
            public ValueTask<IdempotencyBeginResult> TryBeginAsync(IdempotencyStoreKey key, string fingerprint,
                IdempotencyConflictBehavior conflictBehavior, CancellationToken ct) {
                throw new NotSupportedException();
            }

            public ValueTask CompleteAsync(IdempotencyStoreKey key, string payload, bool isFailure, TimeSpan retention,
                CancellationToken ct) {
                throw new NotSupportedException();
            }

            public ValueTask AbandonAsync(IdempotencyStoreKey key, CancellationToken ct) {
                throw new NotSupportedException();
            }

            public ValueTask<int> PurgeCompletedAsync(DateTimeOffset olderThanUtc, CancellationToken ct) {
                owner.PurgedIn.Enqueue(tenant?.TenantId ?? "(none)");
                return ValueTask.FromResult(0);
            }
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider {
        public ConcurrentQueue<string> Errors { get; } = new();

        public ILogger CreateLogger(string categoryName) {
            return new Logger(this);
        }

        public ILogger<T> CreateLogger<T>() {
            return new LoggerFactory([this]).CreateLogger<T>();
        }

        public void Dispose() { }

        private sealed class Logger(CapturingLoggerProvider owner) : ILogger {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) {
                return true;
            }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) {
                if (logLevel >= LogLevel.Error) owner.Errors.Enqueue(formatter(state, exception));
            }
        }
    }
}
