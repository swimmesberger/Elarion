using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// Required data as a step of the plan (ADR-0154, spec 0027): a repeatable step of kind <c>data</c> that runs after the
/// versioned steps and again when its revision changes; <see cref="IMigrationRunner.RunRepeatableStepsAsync"/>, which
/// writes the required data again after a reset; and the seed data, which is no step of the plan. On SQLite, in-process.
/// </summary>
public sealed class RequiredDataTests(SqliteMigrationsFixture fixture) : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RequiredData_RunsWithTheRepeatableSteps_AndAgainOnlyWhenItsRevisionChanges() {
        var connectionString = fixture.CreateConnectionString();

        var applied = await CreateRunner(connectionString, new SystemCustomer("1", "System")).MigrateAsync(TestToken);

        applied.Select(a => $"{a.Step.Kind}:{a.Step.Name}").Should().Equal(
            "sql:V1__create_customers.sql", "sql:V2__add_email.sql", "sql:R__customer_view.sql", "data:SystemCustomer");
        (await ScalarAsync(connectionString, "SELECT name FROM mig_customers WHERE id = 'system'")).Should().Be("System");
        (await CreateRunner(connectionString, new SystemCustomer("1", "System")).MigrateAsync(TestToken)).Should().BeEmpty();

        var revised = await CreateRunner(connectionString, new SystemCustomer("2", "The system")).MigrateAsync(TestToken);

        revised.Should().ContainSingle().Which.Step.Name.Should().Be("SystemCustomer");
        (await ScalarAsync(connectionString, "SELECT name FROM mig_customers WHERE id = 'system'")).Should().Be("The system");
        (await ScalarAsync(connectionString, "SELECT count(*) FROM mig_customers")).Should().Be(1L);
    }

    [Theory]
    [InlineData("", "the system customer", "blank Revision")]
    [InlineData("1", " ", "blank Description")]
    public async Task RequiredData_WithoutARevisionOrADescription_IsAnErrorOfThePlan(string revision, string description,
        string error) {
        var connectionString = fixture.CreateConnectionString();
        var runner = CreateRunner(connectionString, new SystemCustomer(revision, "System") { Description = description });

        var validation = await runner.ValidateAsync(TestToken);

        validation.IsValid.Should().BeFalse();
        validation.Errors.Should().ContainSingle(e => e.Message.Contains(error));
        await runner.Invoking(r => r.MigrateAsync(TestToken)).Should().ThrowAsync<MigrationException>();
    }

    [Fact]
    public async Task RunRepeatableSteps_RunsEveryRepeatableStepAgain_AndRefusesWhileAStepIsPending() {
        var connectionString = fixture.CreateConnectionString();
        var runner = CreateRunner(connectionString, new SystemCustomer("1", "System"));

        (await runner.Invoking(r => r.RunRepeatableStepsAsync(TestToken)).Should().ThrowAsync<MigrationException>())
            .Which.Message.Should().Contain("pending");

        await runner.MigrateAsync(TestToken);
        await ExecuteAsync(connectionString, "DELETE FROM mig_customers");

        var applied = await runner.RunRepeatableStepsAsync(TestToken);

        applied.Select(a => a.Step.Name).Should().Equal("R__customer_view.sql", "SystemCustomer");
        (await ScalarAsync(connectionString, "SELECT count(*) FROM mig_customers")).Should().Be(1L);
        (await runner.ValidateAsync(TestToken)).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task RegisteredRequiredData_JoinsThePlan_AndTheSeedDataRunsInRegistrationOrder() {
        var connectionString = fixture.CreateConnectionString();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(connectionString);
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            options.AddScripts(typeof(RequiredDataTests).Assembly, SqliteMigrationRunnerIntegrationTests.ScriptPrefix + "Basic.");
        });
        services.AddRequiredData<RegisteredCustomer>();
        services.AddRequiredData<RegisteredCustomer>();
        services.AddSeedData<FirstSeed>();
        services.AddSeedData<SecondSeed>();
        await using var provider = services.BuildServiceProvider();

        var applied = await provider.GetRequiredService<IMigrationRunner>().MigrateAsync(TestToken);
        var seeds = await provider.SeedAsync(TestToken);

        applied.Should().ContainSingle(a => a.Step.Kind == MigrationStepKinds.RequiredData);
        seeds.Select(s => s.Description).Should().Equal("first", "second");
        (await ScalarAsync(connectionString, "SELECT group_concat(id, ',') FROM (SELECT id FROM mig_customers ORDER BY id)"))
            .Should().Be("first,registered,second");
    }

    private static IMigrationRunner CreateRunner(string connectionString, IRequiredData data) {
        var options = new MigrationOptions();
        options.AddScripts(typeof(RequiredDataTests).Assembly, SqliteMigrationRunnerIntegrationTests.ScriptPrefix + "Basic.");
        options.AddRequiredData(data);
        return new SqliteMigrationRunner(connectionString, options);
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql) {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(TestToken);
    }

    private static async Task ExecuteAsync(string connectionString, string sql) {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(TestToken);
    }

    private sealed class SystemCustomer(string revision, string name) : IRequiredData {
        public string Revision => revision;

        public string Description { get; init; } = "the system customer";

        public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
            return context.ExecuteSqlAsync(
                $"INSERT INTO mig_customers (id, name) VALUES ('system', '{name}') ON CONFLICT (id) DO UPDATE SET name = excluded.name",
                cancellationToken);
        }
    }

    private sealed class RegisteredCustomer : IRequiredData {
        public string Revision => "1";

        public string Description => "a registered customer";

        public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
            return context.ExecuteSqlAsync("INSERT OR IGNORE INTO mig_customers (id, name) VALUES ('registered', 'r')", cancellationToken);
        }
    }

    private sealed class FirstSeed : ISeedData {
        public string Description => "first";

        public Task SeedAsync(IServiceProvider services, CancellationToken cancellationToken) {
            return InsertAsync(services, "first", cancellationToken);
        }
    }

    private sealed class SecondSeed : ISeedData {
        public string Description => "second";

        public Task SeedAsync(IServiceProvider services, CancellationToken cancellationToken) {
            return InsertAsync(services, "second", cancellationToken);
        }
    }

    private static async Task InsertAsync(IServiceProvider services, string id, CancellationToken cancellationToken) {
        // Each seed runs in a scope of its own: the scoped session is not the one the previous seed used.
        await services.GetRequiredService<ISqlSession>()
            .ExecuteAsync($"INSERT INTO mig_customers (id, name) VALUES ({id}, {id})", cancellationToken);
    }
}
