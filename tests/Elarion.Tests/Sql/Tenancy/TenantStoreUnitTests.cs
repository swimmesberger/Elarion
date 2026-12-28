using System.Data.Common;
using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Tenancy;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// The parts of a store per tenant that need no database (ADR-0160): where each framework store lives, and the pools of
/// a node's tenant stores, opened on first use and closed when idle.
/// </summary>
public sealed class TenantStoreUnitTests {
    [Fact]
    public void EachFrameworkStoreSaysWhereItLives() {
        // The catalog: what belongs to a login or to the node, not to a tenant.
        // The jobs of the whole application, those across tenants (spec 0070, FR-009).
        Elarion.Jobs.Migrations.Catalog.JobsCatalogMigrations.Stream.Store.Should().Be(MigrationStore.Catalog);
        // The audit records of calls in no tenant, and their seals (spec 0164, FR-002).
        Elarion.Auditing.PostgreSql.Migrations.Catalog.AuditCatalogMigrations.Stream.Store.Should().Be(MigrationStore.Catalog);
        Elarion.Auditing.PostgreSql.Sealing.Catalog.AuditSealCatalogMigrations.Stream.Store.Should().Be(MigrationStore.Catalog);
        Elarion.Coordination.PostgreSql.Migrations.RoleLeaseMigrations.Stream.Store.Should().Be(MigrationStore.Catalog);
        Elarion.AppPasswords.PostgreSql.Migrations.AppPasswordMigrations.Stream.Store.Should().Be(MigrationStore.Catalog);
        Elarion.Devices.PostgreSql.Migrations.DeviceMigrations.Stream.Store.Should().Be(MigrationStore.Catalog);
        Elarion.WebPush.Sql.Migrations.Keys.VapidKeyMigrations.Stream.Store.Should().Be(MigrationStore.Catalog);
        Elarion.Sql.Tenancy.Migrations.TenantCatalogMigrations.Stream.Store.Should().Be(MigrationStore.Catalog);
        // An actor's identity has no tenant: its snapshot is the application's (ADR-0166).
        Elarion.Actors.PostgreSql.Migrations.ActorSnapshotMigrations.Stream.Store.Should().Be(MigrationStore.Catalog);

        // The tenant's store: what a request of the tenant writes in its unit of work.
        MigrationStream[] tenant = [
            Elarion.Jobs.Migrations.JobsMigrations.Stream,
            Elarion.Settings.Sql.Migrations.SettingsMigrations.Stream,
            Elarion.Idempotency.PostgreSql.Migrations.IdempotencyMigrations.Stream,
            Elarion.Auditing.PostgreSql.Migrations.AuditMigrations.Stream,
            Elarion.WebPush.Sql.Migrations.WebPushMigrations.Stream,
            Elarion.Authorization.PostgreSql.Migrations.ResourceGrantMigrations.Stream,
            Elarion.WebDav.PostgreSql.Migrations.WebDavMigrations.Stream,
            Elarion.Blobs.PostgreSql.Migrations.Blobs.BlobMigrations.Stream,
            Elarion.Blobs.PostgreSql.Migrations.StagedUploads.StagedUploadMigrations.Stream
        ];
        tenant.Should().OnlyContain(stream => stream.Store == MigrationStore.Tenant);
    }

    [Fact]
    public void APoolIsOpenedOnFirstUseAndClosedOnceIdle() {
        var time = new FakeTimeProvider();
        var provider = new CountingProvider();
        using var pools = new TenantDataSources(provider, new TenantStoreOptions { PoolIdleTimeout = TimeSpan.FromMinutes(4) },
            time);

        var first = pools.Acquire("a");
        var second = pools.Acquire("a");
        second.DataSource.Should().BeSameAs(first.DataSource);
        provider.Created.Should().Be(1);
        first.Dispose();
        second.Dispose();

        time.Advance(TimeSpan.FromMinutes(5));
        pools.Acquire("b").Dispose();

        pools.Count.Should().Be(1);
        provider.Disposed.Should().Be(1);
    }

    [Fact]
    public void AnEvictedPoolIsClosedWhenItsLastLeaseEnds() {
        var provider = new CountingProvider();
        using var pools = new TenantDataSources(provider, new TenantStoreOptions(), TimeProvider.System);
        var lease = pools.Acquire("a");

        pools.Evict("a");

        provider.Disposed.Should().Be(0);
        pools.Count.Should().Be(0);
        lease.Dispose();
        provider.Disposed.Should().Be(1);
        pools.Acquire("a").DataSource.Should().NotBeSameAs(lease.DataSource);
    }

    private sealed class CountingProvider : ITenantStoreProvider {
        public int Created { get; private set; }
        public int Disposed { get; set; }

        public string Locate(string tenantId) {
            return tenantId;
        }

        public DbDataSource CreateDataSource(string location) {
            Created++;
            return new CountedDataSource(this);
        }

        public Task CreateAsync(string location, CancellationToken cancellationToken) {
            return Task.CompletedTask;
        }

        public Task DropAsync(string location, CancellationToken cancellationToken) {
            return Task.CompletedTask;
        }

        public Task ExportAsync(string? location, Stream destination, CancellationToken cancellationToken) {
            return Task.CompletedTask;
        }

        public IMigrationDatabase CreateMigrationDatabase(DbDataSource dataSource, MigrationOptions options,
            ILogger? logger) {
            throw new NotSupportedException();
        }

        public IMigrationDatabaseTools CreateTools(string location, DbDataSource dataSource) {
            throw new NotSupportedException();
        }
    }

    private sealed class CountedDataSource(CountingProvider owner) : DbDataSource {
        public override string ConnectionString => "";

        protected override DbConnection CreateDbConnection() {
            throw new NotSupportedException();
        }

        protected override void Dispose(bool disposing) {
            owner.Disposed++;
            base.Dispose(disposing);
        }
    }
}
