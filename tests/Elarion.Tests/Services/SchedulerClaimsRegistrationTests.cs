using AwesomeAssertions;
using Elarion.Abstractions.Scheduling;
using Elarion.Scheduling;
using Elarion.Migrations;
using Elarion.Scheduling.PostgreSql;
using Elarion.Scheduling.PostgreSql.Migrations;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Services;

public sealed class SchedulerClaimsRegistrationTests {
    [Fact]
    public void AddElarionScheduler_RegistersLocalCoordinatorByDefault() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddElarionScheduler();

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IScheduledOccurrenceCoordinator>()
            .Should().BeOfType<LocalScheduledOccurrenceCoordinator>();
    }

    [Fact]
    public async Task LocalCoordinator_AlwaysClaims() {
        var coordinator = new LocalScheduledOccurrenceCoordinator();
        var occurrence = new ScheduledOccurrence {
            JobName = "job",
            DueTimeUtc = DateTimeOffset.UtcNow
        };

        (await coordinator.TryClaimAsync(occurrence, CancellationToken.None)).Should().BeTrue();
        (await coordinator.TryClaimAsync(occurrence, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public void AddElarionPostgreSqlSchedulerClaims_ReplacesCoordinator_EitherOrder() {
        var before = new ServiceCollection();
        before.AddLogging();
        before.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        before.AddElarionPostgreSql("Host=localhost;Database=elarion");
        before.AddElarionPostgreSqlSchedulerClaims();
        before.AddElarionScheduler();

        var after = new ServiceCollection();
        after.AddLogging();
        after.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        after.AddElarionPostgreSql("Host=localhost;Database=elarion");
        after.AddElarionScheduler();
        after.AddElarionPostgreSqlSchedulerClaims(options => options.ClaimRetention = TimeSpan.FromDays(2));

        foreach (var services in new[] { before, after }) {
            using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<IScheduledOccurrenceCoordinator>()
                .Should().BeOfType<PostgreSqlScheduledOccurrenceCoordinator>();
            provider.GetServices<IHostedService>()
                .Should().ContainSingle(service => service is SchedulerClaimPurgeService);
        }
    }

    [Fact]
    public void AddElarionPostgreSqlSchedulerClaims_RegistersItsMigrationStreamAndTableStep_Once() {
        var services = new ServiceCollection();

        services.AddElarionPostgreSqlSchedulerClaims();
        services.AddElarionPostgreSqlSchedulerClaims();

        using var provider = services.BuildServiceProvider();
        var stream = provider.GetServices<MigrationStream>().Should().ContainSingle().Subject;
        stream.Name.Should().Be("Elarion.Scheduling");
        stream.Schema.Should().BeNull();
        stream.HistoryTableName.Should().Be("elarion_scheduler_schema_history");
        provider.GetServices<ICodeMigration>().Should().ContainSingle()
            .Which.Should().BeOfType<SchedulerClaimsTableMigration>()
            .Which.Version.Should().Be("1");
    }
}
