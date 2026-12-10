using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.Authorization;
using Elarion.Authorization.EntityFrameworkCore;
using Elarion.Authorization.PostgreSql;
using Elarion.Authorization.PostgreSql.Migrations;
using Elarion.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// What <c>AddElarionPostgreSqlResourceGrants</c> and <c>AddElarionResourceGrantFilters</c> register, and the EF Core
/// read mapping of the grants table (ADR-0145).
/// </summary>
public sealed class ResourceGrantRegistrationTests {
    [Fact]
    public void TheStoreRegistration_ReplacesTheFailClosedDefault_InEitherOrder() {
        var before = new ServiceCollection();
        before.AddElarionPostgreSqlResourceGrants();
        before.AddElarionAuthorization();
        var after = new ServiceCollection();
        after.AddElarionAuthorization();
        after.AddElarionPostgreSqlResourceGrants();

        foreach (var services in new[] { before, after }) {
            services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(IResourceAuthorizer))
                .Which.ImplementationType.Should().Be<PostgreSqlGrantResourceAuthorizer>();
            services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(IResourceGrantStore))
                .Which.Lifetime.Should().Be(ServiceLifetime.Scoped);
        }
    }

    [Fact]
    public void TheStoreRegistration_RegistersItsMigrationStreamAndTableStep_Once() {
        var services = new ServiceCollection();

        services.AddElarionPostgreSqlResourceGrants();
        services.AddElarionPostgreSqlResourceGrants();

        using var provider = services.BuildServiceProvider();
        var stream = provider.GetServices<MigrationStream>().Should().ContainSingle().Subject;
        stream.Name.Should().Be("Elarion.ResourceGrants");
        stream.Schema.Should().BeNull();
        stream.HistoryTableName.Should().Be("elarion_resource_grants_schema_history");
        provider.GetServices<ICodeMigration>().Should().ContainSingle()
            .Which.Should().BeOfType<ResourceGrantsTableMigration>()
            .Which.Version.Should().Be("1");
    }

    [Fact]
    public void TheFilterRegistration_RegistersOnlyTheGrantSource() {
        var services = new ServiceCollection();

        services.AddElarionResourceGrantFilters<GrantsReadContext>();

        services.Should().ContainSingle()
            .Which.ServiceType.Should().Be<IResourceGrantSource>();
    }

    [Fact]
    public void TheReadMapping_IsExcludedFromEfCoreMigrations_WithTheStoresTableAndColumns() {
        using var context = new GrantsReadContext(
            new DbContextOptionsBuilder<GrantsReadContext>().UseNpgsql("Host=unused").Options);

        var entity = context.GetService<IDesignTimeModel>().Model
            .FindEntityType(typeof(ResourceGrantEntity))!;

        entity.GetTableName().Should().Be("elarion_resource_grants");
        entity.GetSchema().Should().BeNull();
        entity.IsTableExcludedFromMigrations().Should().BeTrue();
        var table = StoreObjectIdentifier.Table("elarion_resource_grants");
        entity.GetProperties().Select(property => property.GetColumnName(table)).Should().BeEquivalentTo(
            "resource_type", "resource_id", "principal_kind", "principal_id", "operation");
        entity.FindPrimaryKey()!.Properties.Should().HaveCount(5);
    }

    private sealed class GrantsReadContext(DbContextOptions<GrantsReadContext> options) : DbContext(options) {
        protected override void OnModelCreating(ModelBuilder modelBuilder) {
            modelBuilder.ApplyElarionResourceGrants();
        }
    }
}
