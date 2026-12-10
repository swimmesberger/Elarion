using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.SqlMapping;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The ADR-0057 execution model against real PostgreSQL: per-script transactions with the history row
/// committed alongside (no repair, no failed-row limbo for transactional scripts), the no-transaction
/// directive with its explicit failed state and <see cref="IMigrationRunner.ResolveFailedAsync"/>
/// recovery, out-of-order policy, baselining, and advisory-lock serialization of concurrent runners.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlMigrationRunnerIntegrationTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migrate_AppliesVersionedThenRepeatable_AndSecondRunIsNoOp() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        var runner = CreateRunner(connectionString, "Basic.");

        var pendingBefore = await runner.GetPendingAsync(TestToken);
        pendingBefore.Select(p => p.Name).Should().Equal(
            "V1__create_customers.sql", "V2__add_email.sql", "R__customer_view.sql");

        var applied = await runner.MigrateAsync(TestToken);
        applied.Select(a => a.Step.Version).Should().Equal("1", "2", null);

        // The schema is really there: the view selects the column V2 added the table for.
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync(TestToken);
            await using var command = new NpgsqlCommand(
                "INSERT INTO mig_customers (id, name, email) VALUES (gen_random_uuid(), 'a', 'a@example.org'); SELECT count(*) FROM mig_customer_names;",
                connection);
            (await command.ExecuteScalarAsync(TestToken)).Should().Be(1L);
        }

        (await runner.MigrateAsync(TestToken)).Should().BeEmpty();
        var validation = await runner.ValidateAsync(TestToken);
        validation.IsValid.Should().BeTrue();
        validation.Pending.Should().BeEmpty();
    }

    [Fact]
    public async Task Migrate_RepeatableWithChangedChecksum_RerunsOnlyThatScript() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        await CreateRunner(connectionString, "Basic.").MigrateAsync(TestToken);

        // Same versioned scripts, changed view body: only the repeatable reruns.
        var changed = CreateRunner(connectionString, "RepeatableChanged.");
        var applied = await changed.MigrateAsync(TestToken);
        applied.Should().ContainSingle().Which.Step.Name.Should().Be("R__customer_view.sql");

        // The re-applied view now exposes the email column, and a new history row was appended.
        (await ScalarAsync(connectionString, "SELECT count(email) FROM mig_customer_names")).Should().Be(0L);
        (await ScalarAsync(
            connectionString,
            "SELECT count(*) FROM elarion_schema_history WHERE step_name = 'R__customer_view.sql'")).Should().Be(2L);

        (await changed.MigrateAsync(TestToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task Migrate_EditedAppliedScript_FailsNamingScriptAndBothChecksums() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        await CreateRunner(connectionString, "Basic.").MigrateAsync(TestToken);

        var edited = CreateRunner(connectionString, "BasicEdited.");
        var act = () => edited.MigrateAsync(TestToken);
        var failure = await act.Should().ThrowAsync<MigrationException>();
        failure.Which.Message.Should().Contain("V1__create_customers.sql").And.Contain("Checksum mismatch");

        var validation = await edited.ValidateAsync(TestToken);
        validation.IsValid.Should().BeFalse();
        validation.Errors.Should().ContainSingle(e => e.StepName == "V1__create_customers.sql");
    }

    [Fact]
    public async Task Migrate_FailedTransactionalScript_RollsBackAndLeavesNoHistoryRow() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);

        var broken = CreateRunner(connectionString, "FailTx.");
        var act = () => broken.MigrateAsync(TestToken);
        (await act.Should().ThrowAsync<MigrationExecutionException>())
            .Which.StepName.Should().Be("V2__extend_things.sql");

        // V2's INSERT rolled back with its transaction, and no history row exists for it.
        (await ScalarAsync(connectionString, "SELECT count(*) FROM mig_things")).Should().Be(1L);
        (await ScalarAsync(connectionString, "SELECT count(*) FROM elarion_schema_history")).Should().Be(1L);

        // Fixing the script is the whole recovery — no resolve step, no repair.
        var applied = await CreateRunner(connectionString, "FailTxFixed.").MigrateAsync(TestToken);
        applied.Should().ContainSingle().Which.Step.Version.Should().Be("2");
        (await ScalarAsync(connectionString, "SELECT count(*) FROM mig_things")).Should().Be(2L);
    }

    [Fact]
    public async Task Migrate_NoTransactionDirective_RunsCreateIndexConcurrently() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);

        await CreateRunner(connectionString, "NoTx.").MigrateAsync(TestToken);

        (await ScalarAsync(
            connectionString,
            "SELECT count(*) FROM pg_indexes WHERE indexname = 'mig_events_val_idx'")).Should().Be(1L);
    }

    [Fact]
    public async Task Migrate_NoTransactionFailure_FailsClosedUntilResolvedRetry() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);

        var broken = CreateRunner(connectionString, "NoTxFail.");
        var act = () => broken.MigrateAsync(TestToken);
        (await act.Should().ThrowAsync<MigrationExecutionException>())
            .Which.Message.Should().Contain("ResolveFailedAsync");

        // The partial effect stuck (no transaction) and an explicit failed row was recorded.
        (await ScalarAsync(connectionString, "SELECT count(*) FROM mig_points")).Should().Be(1L);
        (await ScalarAsync(
            connectionString,
            "SELECT count(*) FROM elarion_schema_history WHERE outcome = 'failed' AND version = '2'")).Should().Be(1L);

        // Every subsequent run fails closed, naming the recovery.
        var blocked = () => broken.MigrateAsync(TestToken);
        (await blocked.Should().ThrowAsync<MigrationFailedStateException>()).Which.Version.Should().Be("2");

        // Retry after fixing the script (idempotent against the partial state).
        var fixedRunner = CreateRunner(connectionString, "NoTxFailFixed.");
        await fixedRunner.ResolveFailedAsync("2", ResolveAction.Retry, cancellationToken: TestToken);
        var applied = await fixedRunner.MigrateAsync(TestToken);
        applied.Should().ContainSingle().Which.Step.Version.Should().Be("2");
        (await ScalarAsync(
                connectionString,
                "SELECT count(*) FROM information_schema.columns WHERE table_name = 'mig_points' AND column_name = 'extra'"))
            .Should().Be(1L);
    }

    [Fact]
    public async Task ResolveFailed_MarkApplied_DeclaresTheVersionDone() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);

        var runner = CreateRunner(connectionString, "NoTxFail.");
        var act = () => runner.MigrateAsync(TestToken);
        await act.Should().ThrowAsync<MigrationExecutionException>();

        await runner.ResolveFailedAsync("2", ResolveAction.MarkApplied, cancellationToken: TestToken);

        (await runner.MigrateAsync(TestToken)).Should().BeEmpty();
        (await runner.ValidateAsync(TestToken)).IsValid.Should().BeTrue();
        (await ScalarAsync(
            connectionString,
            "SELECT count(*) FROM elarion_schema_history WHERE outcome = 'applied' AND version = '2'")).Should().Be(1L);
    }

    [Fact]
    public async Task ResolveFailed_WithoutFailedRow_Throws() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        var runner = CreateRunner(connectionString, "Basic.");
        await runner.MigrateAsync(TestToken);

        var act = () => runner.ResolveFailedAsync("1", ResolveAction.Retry, cancellationToken: TestToken);
        (await act.Should().ThrowAsync<MigrationException>()).Which.Message.Should().Contain("No failed migration");
    }

    [Fact]
    public async Task Migrate_OutOfOrderWarn_AppliesAndRecordsTrueExecutionOrder() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        await CreateRunner(connectionString, "OutOfOrderA.").MigrateAsync(TestToken);

        var applied = await CreateRunner(connectionString, "OutOfOrderB.").MigrateAsync(TestToken);
        applied.Should().ContainSingle().Which.Step.Version.Should().Be("2");

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand(
            "SELECT version FROM elarion_schema_history ORDER BY installed_rank", connection);
        await using var reader = await command.ExecuteReaderAsync(TestToken);
        var versions = new List<string>();
        while (await reader.ReadAsync(TestToken)) versions.Add(reader.GetString(0));

        versions.Should().Equal("1", "3", "2");
    }

    [Fact]
    public async Task Migrate_OutOfOrderDeny_FailsNamingTheScript() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        await CreateRunner(connectionString, "OutOfOrderA.").MigrateAsync(TestToken);

        var denying = CreateRunner(connectionString, "OutOfOrderB.", o => o.OutOfOrder = OutOfOrderPolicy.Deny);
        var act = () => denying.MigrateAsync(TestToken);
        (await act.Should().ThrowAsync<MigrationException>()).Which.Message.Should().Contain("V2__two.sql");

        var validation = await denying.ValidateAsync(TestToken);
        validation.Errors.Should().ContainSingle(e => e.StepName == "V2__two.sql");
    }

    [Fact]
    public async Task Baseline_SkipsVersionsAtOrBelow_AndRequiresEmptyHistory() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        var runner = CreateRunner(connectionString, "Baseline.");

        await runner.BaselineAsync("1", cancellationToken: TestToken);
        var applied = await runner.MigrateAsync(TestToken);
        applied.Should().ContainSingle().Which.Step.Version.Should().Be("2");

        (await ScalarAsync(connectionString, "SELECT to_regclass('mig_base_one') IS NULL")).Should().Be(true);
        (await ScalarAsync(connectionString, "SELECT to_regclass('mig_base_two') IS NOT NULL")).Should().Be(true);

        var again = () => runner.BaselineAsync("2", cancellationToken: TestToken);
        (await again.Should().ThrowAsync<MigrationException>()).Which.Message.Should().Contain("already has");
    }

    [Fact]
    public async Task BaselineScript_BuildsANewDatabaseFromPgDumpsOutput_AndSkipsTheStepsItStandsFor() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        var runner = CreateRunner(connectionString, "BaselineAdded.");

        (await runner.GetPendingAsync(TestToken)).Select(p => p.Name).Should().Equal(
            "B2__baseline.sql", "V3__add_note.sql", "R__order_view.sql");

        var applied = await runner.MigrateAsync(TestToken);

        applied.Select(a => $"{a.Step.Name}:{a.Outcome}").Should().Equal(
            "B2__baseline.sql:Baseline", "V3__add_note.sql:Applied", "R__order_view.sql:Applied");
        (await StringsAsync(connectionString,
                "SELECT kind || ':' || coalesce(version, '-') || ':' || step_name || ':' || outcome || ':' || (checksum IS NOT NULL) FROM elarion_schema_history ORDER BY installed_rank"))
            .Should().Equal("sql:2:B2__baseline.sql:baseline:true", "sql:3:V3__add_note.sql:applied:true",
                "sql:-:R__order_view.sql:applied:true");

        // The dump's empty search path did not outlive it: the later unqualified step landed in public.
        (await ScalarAsync(connectionString,
            "SELECT count(*) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'mig_orders' AND column_name = 'note'"))
            .Should().Be(1L);
        (await ScalarAsync(connectionString, "SELECT count(*) FROM pg_trigger WHERE tgname = 'mig_orders_total'"))
            .Should().Be(1L);

        (await runner.MigrateAsync(TestToken)).Should().BeEmpty();
        (await runner.ValidateAsync(TestToken)).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task BaselineScript_IsIgnoredByADeployedDatabase_AndTheStepsItStandsForMayBeDeleted() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        await CreateRunner(connectionString, "BaselineHistory.").MigrateAsync(TestToken);

        var withBaseline = await CreateRunner(connectionString, "BaselineAdded.").MigrateAsync(TestToken);
        withBaseline.Select(a => a.Step.Name).Should().Equal("V3__add_note.sql");

        var pruned = CreateRunner(connectionString, "BaselinePruned.");
        var validation = await pruned.ValidateAsync(TestToken);
        validation.IsValid.Should().BeTrue();
        validation.Pending.Should().BeEmpty();
        (await pruned.MigrateAsync(TestToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task BaselineScript_EditedAfterItRan_StillValidates() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        await CreateRunner(connectionString, "BaselinePruned.").MigrateAsync(TestToken);

        var edited = CreateRunner(connectionString, "BaselinePrunedEdited.");

        (await edited.ValidateAsync(TestToken)).IsValid.Should().BeTrue();
        (await edited.MigrateAsync(TestToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task BaselineScript_RefusesADatabaseBehindIt_WhenItsStepsWereDeleted() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        await CreateRunner(connectionString, "BaselineFirstOnly.").MigrateAsync(TestToken);

        var pruned = CreateRunner(connectionString, "BaselinePruned.");
        var act = () => pruned.MigrateAsync(TestToken);

        (await act.Should().ThrowAsync<MigrationException>()).Which.Message.Should()
            .Contain("ends at version 1").And.Contain("B2__baseline.sql");
        (await pruned.ValidateAsync(TestToken)).Errors.Should().ContainSingle(e => e.StepName == "B2__baseline.sql");
        (await ScalarAsync(connectionString, "SELECT count(*) FROM elarion_schema_history")).Should().Be(1L);

        // With the steps still in the plan, the same database catches up through them.
        var caughtUp = await CreateRunner(connectionString, "BaselineAdded.").MigrateAsync(TestToken);
        caughtUp.Select(a => a.Step.Name).Should().Equal("V2__add_total.sql", "V3__add_note.sql", "R__order_view.sql");
    }

    [Fact]
    public async Task BaselineScript_DumpedFromASchema_RunsIntoThatSchema() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        var runner = CreateRunner(InSchema(connectionString, "mig_app"), "BaselineInSchema.");

        var applied = await runner.MigrateAsync(TestToken);

        applied.Select(a => a.Outcome).Should().Equal(
            MigrationOutcome.Baseline, MigrationOutcome.Applied, MigrationOutcome.Applied);
        (await ScalarAsync(connectionString,
            "SELECT count(*) FROM information_schema.columns WHERE table_schema = 'mig_app' AND table_name = 'mig_orders' AND column_name = 'note'"))
            .Should().Be(1L);
        (await ScalarAsync(connectionString, "SELECT to_regclass('public.mig_orders') IS NULL")).Should().Be(true);
        (await ScalarAsync(connectionString, "SELECT count(*) FROM mig_app.elarion_schema_history")).Should().Be(3L);
    }

    [Fact]
    public async Task BaselineScript_ThatFails_LeavesNothingAndAnEmptyHistory() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);

        var act = () => CreateRunner(connectionString, "BaselineFails.").MigrateAsync(TestToken);

        (await act.Should().ThrowAsync<MigrationExecutionException>()).Which.Message.Should()
            .Contain("B1__broken.sql").And.Contain("rolled back");
        (await ScalarAsync(connectionString, "SELECT count(*) FROM elarion_schema_history")).Should().Be(0L);
        (await ScalarAsync(connectionString, "SELECT to_regclass('mig_broken_baseline') IS NULL")).Should().Be(true);
    }

    [Fact]
    public async Task BaselineScript_DoesNotRunOnADatabaseThatBaselineAsyncAdopted() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        var runner = CreateRunner(connectionString, "BaselineAdded.");

        await runner.BaselineAsync("2", cancellationToken: TestToken);

        (await runner.GetPendingAsync(TestToken)).Select(p => p.Name).Should().Equal(
            "V3__add_note.sql", "R__order_view.sql");
    }

    [Fact]
    public async Task Migrate_WithSearchPathSchema_CreatesItAndRunsPrefixFreeScriptsInsideIt() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        var runner = CreateRunner(InSchema(connectionString, "mig_app"), "Basic.");

        var applied = await runner.MigrateAsync(TestToken);
        applied.Select(a => a.Step.Version).Should().Equal("1", "2", null);

        // The schema did not exist beforehand — the runner created it — and the prefix-free scripts landed
        // there rather than in the connection's default schema.
        (await ScalarAsync(connectionString, "SELECT to_regclass('public.mig_customers') IS NULL")).Should().Be(true);
        (await ScalarAsync(connectionString, "SELECT to_regclass('mig_app.mig_customers') IS NOT NULL")).Should().Be(true);
        (await ScalarAsync(connectionString, "SELECT to_regclass('mig_app.mig_customer_names') IS NOT NULL"))
            .Should().Be(true);

        // The history table lives in the schema too, so a second run is a no-op rather than a re-apply.
        (await ScalarAsync(connectionString, "SELECT count(*) FROM mig_app.elarion_schema_history")).Should().Be(3L);
        (await ScalarAsync(connectionString, "SELECT to_regclass('public.elarion_schema_history') IS NULL"))
            .Should().Be(true);
        (await runner.MigrateAsync(TestToken)).Should().BeEmpty();
        (await runner.ValidateAsync(TestToken)).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Migrate_WithSearchPathSchema_IsIndependentOfTheSameScriptsInAnotherSchema() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);

        await CreateRunner(InSchema(connectionString, "mig_tenant_a"), "Basic.").MigrateAsync(TestToken);
        var second = CreateRunner(InSchema(connectionString, "mig_tenant_b"), "Basic.");

        // The second schema starts empty: its own history table decides, not the first schema's.
        (await second.GetPendingAsync(TestToken)).Should().HaveCount(3);
        (await second.MigrateAsync(TestToken)).Should().HaveCount(3);
        (await ScalarAsync(connectionString, "SELECT to_regclass('mig_tenant_b.mig_customers') IS NOT NULL"))
            .Should().Be(true);
    }

    [Fact]
    public async Task Migrate_WithSearchPathSchema_LeavesAnExistingSchemaAlone() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        await ScalarAsync(connectionString, "CREATE SCHEMA mig_preexisting; SELECT 1");

        await CreateRunner(InSchema(connectionString, "mig_preexisting"), "Basic.").MigrateAsync(TestToken);

        (await ScalarAsync(connectionString, "SELECT to_regclass('mig_preexisting.mig_customers') IS NOT NULL"))
            .Should().Be(true);
    }

    [Fact]
    public void Runner_WithNonIdentifierSearchPathSchema_FailsBeforeConnecting() {
        var connectionString = InSchema("Host=localhost;Database=nowhere;Username=u;Password=p", "app\"; DROP TABLE x");

        var act = () => new PostgreSqlMigrationRunner(connectionString, new MigrationOptions());

        act.Should().Throw<MigrationException>().WithMessage("*not a plain identifier*");
    }

    /// <summary>Points a connection string at a schema exactly as <c>AddElarionPostgreSql(schema:)</c> does.</summary>
    private static string InSchema(string connectionString, string schema) {
        return new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString;
    }

    [Fact]
    public async Task ConcurrentRunners_SerializeOnTheAdvisoryLock() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var connectionString = await fixture.CreateDatabaseAsync(TestToken);
        var first = CreateRunner(connectionString, "Basic.");
        var second = CreateRunner(connectionString, "Basic.");

        var results = await Task.WhenAll(first.MigrateAsync(TestToken), second.MigrateAsync(TestToken));

        // The loser waited on the lock, re-read history, and applied nothing (or the remainder — never a duplicate).
        results.SelectMany(r => r).Should().HaveCount(3);
        (await ScalarAsync(connectionString, "SELECT count(*) FROM elarion_schema_history")).Should().Be(3L);
        (await ScalarAsync(connectionString, "SELECT count(*) FROM mig_customers")).Should().Be(0L);
    }

    [Fact]
    public async Task Migrate_FromAConnectionString_LeavesNpgsqlsPoolRegistryUntouched() {
        // A suite that migrates one fresh database per test would otherwise leak a registered data source per
        // database for the life of the process; the runner's dedicated session is unpooled and self-owned.
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var marker = $"migrate-{Guid.CreateVersion7():N}";
        var connectionString = NpgsqlPoolRegistry.Mark(await fixture.CreateDatabaseAsync(TestToken), marker);

        await CreateRunner(connectionString, "Basic.").MigrateAsync(TestToken);
        await CreateRunner(connectionString, "Basic.").ValidateAsync(TestToken);

        NpgsqlPoolRegistry.Contains(marker).Should().BeFalse();
    }

    private static IMigrationRunner CreateRunner(
        string connectionString,
        string scenario,
        Action<MigrationOptions>? configure = null) {
        var options = new MigrationOptions();
        options.AddScripts(
            typeof(PostgreSqlMigrationRunnerIntegrationTests).Assembly,
            MigrationScriptDiscoveryTests.ScriptPrefix + scenario);
        configure?.Invoke(options);
        return new PostgreSqlMigrationRunner(connectionString, options);
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(TestToken);
    }

    private static async Task<IReadOnlyList<string>> StringsAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(TestToken);
        var values = new List<string>();
        while (await reader.ReadAsync(TestToken)) values.Add(reader.GetString(0));

        return values;
    }
}
