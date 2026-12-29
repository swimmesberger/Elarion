using AwesomeAssertions;
using Elarion.Abstractions.Idempotency;
using Elarion.Idempotency;
using Elarion.Idempotency.PostgreSql;
using Elarion.Idempotency.PostgreSql.Migrations;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Idempotency;

public sealed class IdempotencyPostgreSqlRegistrationTests {
    [Fact]
    public async Task AddElarionPostgreSqlIdempotency_ReplacesTheInMemoryStore_EitherOrder() {
        var before = new ServiceCollection();
        before.AddLogging();
        before.AddElarionPostgreSql("Host=localhost;Database=elarion");
        before.AddElarionPostgreSqlIdempotency();
        before.AddElarionIdempotency();

        var after = new ServiceCollection();
        after.AddLogging();
        after.AddElarionPostgreSql("Host=localhost;Database=elarion");
        after.AddElarionIdempotency();
        after.AddElarionPostgreSqlIdempotency(options => options.PollingInterval = TimeSpan.FromMinutes(5));

        foreach (var services in new[] { before, after }) {
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IIdempotencyStore>().Should().BeOfType<PostgreSqlIdempotencyStore>();
            provider.GetServices<IHostedService>().Should().ContainSingle(service => service is IdempotencyKeyPurgeService);
        }
    }

    [Fact]
    public void Spec0155_FR009_TheHostsOptionsHold_AfterTheDefaultAsBefore() {
        var services = new ServiceCollection();
        services.AddElarionPostgreSqlIdempotency();

        services.AddElarionPostgreSqlIdempotency(options => options.PollingInterval = TimeSpan.FromMinutes(5));
        services.AddElarionPostgreSqlIdempotency();

        using var provider = services.BuildServiceProvider();
        provider.GetServices<IdempotencyPurgeOptions>().Should().ContainSingle()
            .Which.PollingInterval.Should().Be(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void AddElarionPostgreSqlIdempotency_RegistersItsMigrationStreamAndTableStep_Once() {
        var services = new ServiceCollection();

        services.AddElarionPostgreSqlIdempotency();
        services.AddElarionPostgreSqlIdempotency();

        using var provider = services.BuildServiceProvider();
        var stream = provider.GetServices<MigrationStream>().Should().ContainSingle().Subject;
        stream.Name.Should().Be("Elarion.Idempotency");
        stream.Schema.Should().BeNull();
        stream.HistoryTableName.Should().Be("elarion_idempotency_schema_history");
        provider.GetServices<ICodeMigration>().Should().ContainSingle()
            .Which.Should().BeOfType<IdempotencyKeysTableMigration>()
            .Which.Version.Should().Be("1");
    }
}
