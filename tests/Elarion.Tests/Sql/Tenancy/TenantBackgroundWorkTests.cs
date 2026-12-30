using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;
using Elarion.Auditing.PostgreSql;
using Elarion.Idempotency.PostgreSql;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// The framework's background work under a store per tenant (ADR-0164, spec 0033): the loop across stores visits every
/// tenant store the node serves, with scopes inside the tenant; the purges run in every store, a tenant that fails does not stop the others, and a host with one database has no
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
            services.AddElarionTenantStores(SqliteTenantStores.In(_catalog, _directory));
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
            // Two scopes of one store, as a worker opens one to find its work and one for a piece of it: both inside the tenant.
            await using var first = scopes.CreateAsyncScope();
            await using var second = scopes.CreateAsyncScope();
            var tenant = first.ServiceProvider.GetRequiredService<ITenantContext>().TenantId!;
            await first.ServiceProvider.GetRequiredService<ISqlSession>()
                .ExecuteAsync($"INSERT INTO contacts (id, name) VALUES ({"work-" + tenant}, 'x')", token);
            seen.Add((tenant, first.ServiceProvider.GetRequiredService<ITenantContext>().TenantId,
                second.ServiceProvider.GetRequiredService<ITenantContext>().TenantId));
        }, Ct);

        results.Select(r => r.Store).Should().BeEquivalentTo("a", "b");
        results.Should().OnlyContain(r => r.Succeeded);
        seen.Should().OnlyContain(s => s.First == s.Tenant && s.Second == s.Tenant);
        (await host.ContactsAsync("a", Ct)).Should().Equal("owner", "work-a");
        (await host.ContactsAsync("b", Ct)).Should().Equal("owner", "work-b");
    }

    [Fact]
    public async Task TheAuditRetentionPurgeRunsInEveryTenantsStore() {
        await using var host = await TwoTenantsAsync(static services => services.AddScoped<AuditStores>());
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
            services.AddElarionTenantStores(SqliteTenantStores.In(fixture.CreateConnectionString(), _directory),
                options => options.Tenant = "acme"));

        host.Services.GetService<IStoreLoop>().Should().NotBeNull();
        single.Services.GetService<IStoreLoop>().Should().BeNull();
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
