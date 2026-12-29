using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.SqlMapping.Search;

/// <summary>
/// The function in the database (spec 0166, FR-011 to FR-013): when it is created, for whom, and that it answers what it
/// always answered. Docker-gated; each test gets a database of its own.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SearchMigrationTests(SqlSearchFixture fixture) : IClassFixture<SqlSearchFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<T> ValueAsync<T>(IServiceProvider host, SqlInterpolatedStringHandler sql) {
        await using var db = new SqlSession(host.GetRequiredService<ISqlDatabase>());
        return (await db.QueryValueAsync<T>(sql, Ct))!;
    }

    [Fact]
    public async Task WithoutTheRegistration_TheDatabaseGetsNothingNew() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var host = await fixture.MigratedAsync(static _ => { }, search: false);

        (await ValueAsync<long>(host,
                $"SELECT count(*) FROM pg_proc WHERE proname LIKE 'elarion%' OR pronamespace = 'public'::regnamespace"))
            .Should().Be(0);
        (await ValueAsync<bool>(host, $"SELECT to_regclass('elarion_search_schema_history') IS NULL")).Should().BeTrue();
    }

    [Fact]
    public async Task TheFunctionIsOneStepWithItsOwnHistory_AndRunsOnce() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var host = await fixture.HostAsync(static services => {
            services.AddElarionPostgreSqlSearch();
            services.AddCodeMigration<SearchedTables>();
        });
        var runner = host.GetRequiredService<IMigrationRunner>();

        var applied = await runner.MigrateAsync(Ct);

        applied.Select(static result => (result.Step.Stream, result.Step.Version))
            .Should().StartWith([("Elarion.Search", "1")]).And.ContainSingle(static step => step.Stream == "Elarion.Search");
        (await ValueAsync<string>(host, $"SELECT string_agg(version, ',') FROM elarion_search_schema_history")).Should().Be("1");
        (await runner.MigrateAsync(Ct)).Should().BeEmpty();
    }

    // A module sorts before the framework's stream and names nothing it depends on.
    [Fact]
    public async Task AModulesFirstMigrationUsesTheFunction_OnAnEmptyDatabase() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var host = await fixture.HostAsync(static services => {
            services.AddElarionMigrationStream(new MigrationStream {
                Name = "Accounts", Schema = "accounts",
                Scopes = [new MigrationStreamScope(typeof(ModuleSteps.AccountsTable).Assembly, typeof(ModuleSteps.AccountsTable).Namespace)]
            });
            services.AddCodeMigration<ModuleSteps.AccountsTable>();
        });

        await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        (await ValueAsync<string>(host, $"INSERT INTO accounts.accounts (name) VALUES ('Müller') RETURNING search"))
            .Should().Be(" muller");
    }

    // Applications store what the function answers, so a changed answer needs a function of another name (ADR-0319).
    [Fact]
    public async Task TheFunctionAnswersWhatItAlwaysAnswered() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var db = new SqlSession(fixture.Plain.GetRequiredService<ISqlDatabase>());

        foreach (var pair in SearchTextCases.Read().Folded)
            (await db.QueryValueAsync<string>($"SELECT elarion_search_text({pair[0]})", Ct)).Should().Be(pair[1],
                $"stored texts hold it for '{pair[0]}'; a corrected folding is a new function");

        (await db.QueryValueOrDefaultAsync<string>($"SELECT elarion_search_text(NULL)", Ct)).Should().BeNull();
    }
}
