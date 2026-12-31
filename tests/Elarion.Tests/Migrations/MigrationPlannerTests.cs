using AwesomeAssertions;
using Elarion.Migrations;
using Xunit;

namespace Elarion.Tests.Migrations;

public sealed class MigrationPlannerTests {
    private sealed class StubCodeMigration(string version) : ICodeMigration {
        public string Version => version;

        public string Description => "stub";

        public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
            return Task.CompletedTask;
        }
    }

    private static MigrationStepCatalog Catalog(params string[] codeVersions) {
        var source = new CodeMigrationStepSource(codeVersions.Select(v => (ICodeMigration)new StubCodeMigration(v)));
        return MigrationStepCatalog.Build([source], EmptyServiceProvider.Instance);
    }

    /// <summary>Script steps by prefix and version: <c>V1</c>, <c>B2</c>, or <c>R</c> for one repeatable.</summary>
    private static MigrationStepCatalog ScriptCatalog(params string[] scripts) {
        var steps = scripts.Select(script => new ScriptMigrationStep {
            ResourceName = script + "__s.sql",
            ScriptName = script + "__s.sql",
            Sql = "SELECT 1;",
            ContentChecksum = "c" + script,
            NoTransaction = false,
            ParsedVersion = script == "R" ? null : Version(script[1..]),
            ScriptDescription = "s",
            IsBaseline = script[0] == 'B'
        }).ToList<MigrationStep>();
        return MigrationStepCatalog.Build([new FixedStepSource(steps)], EmptyServiceProvider.Instance);
    }

    private static MigrationVersion Version(string text) {
        MigrationVersion.TryParse(text, out var version).Should().BeTrue();
        return version!;
    }

    private sealed class FixedStepSource(IReadOnlyList<MigrationStep> steps) : IMigrationStepSource {
        public MigrationStepSet Discover(IServiceProvider services) {
            return new MigrationStepSet { Steps = steps, Errors = [] };
        }
    }

    private static AppliedMigrationRow Row(int rank, string kind, string? version, string outcome,
        string? checksum = null) {
        return new AppliedMigrationRow {
            InstalledRank = rank,
            Kind = kind,
            Version = version,
            Description = "d",
            StepName = "n",
            Checksum = checksum,
            Outcome = outcome
        };
    }

    [Fact]
    public void CodeSteps_AreOrderedByVersionAndSkippedOnceRecorded() {
        var catalog = Catalog("3", "1", "2");

        var plan = MigrationPlanner.Build(catalog, [Row(1, "code", "1", "applied")]);

        plan.PendingVersioned.Select(p => p.Version!.Text).Should().Equal("2", "3");
        plan.Errors.Should().BeEmpty();
    }

    [Fact]
    public void SatisfiedRow_CountsAsDone() {
        var plan = MigrationPlanner.Build(Catalog("1"), [Row(1, "code", "1", "satisfied")]);

        plan.PendingVersioned.Should().BeEmpty();
    }

    [Fact]
    public void VersionRecordedForAnotherKind_IsAnError() {
        var plan = MigrationPlanner.Build(Catalog("1"), [Row(1, "sql", "1", "applied", "abc")]);

        plan.Errors.Should().ContainSingle().Which.Message.Should().Contain("'sql' step").And.Contain("'code' step");
    }

    [Fact]
    public void BaselineRow_DoesNotPinTheKindOfTheStepAtThatVersion() {
        var plan = MigrationPlanner.Build(Catalog("1", "2"), [Row(1, "baseline", "1", "baseline")]);

        plan.Errors.Should().BeEmpty();
        plan.PendingVersioned.Select(p => p.Version!.Text).Should().Equal("2");
    }

    [Fact]
    public void EmptyHistory_StartsWithTheNewestBaselineScript_AndSkipsWhatItStandsFor() {
        var plan = MigrationPlanner.Build(ScriptCatalog("V1", "V2", "V3", "B1", "B2", "R"), []);

        plan.Errors.Should().BeEmpty();
        plan.PendingBaseline!.Step.Name.Should().Be("B2__s.sql");
        plan.PendingVersioned.Select(p => p.Step.Name).Should().Equal("V3__s.sql");
        plan.Pending.Select(p => p.Step.Name).Should().Equal("B2__s.sql", "V3__s.sql", "R__s.sql");
    }

    [Fact]
    public void HistoryWithRows_RunsNoBaselineScript() {
        var plan = MigrationPlanner.Build(ScriptCatalog("V1", "V2", "V3", "B2"), [Row(1, "sql", "1", "applied")]);

        plan.Errors.Should().BeEmpty();
        plan.PendingBaseline.Should().BeNull();
        plan.PendingVersioned.Select(p => p.Version!.Text).Should().Equal("2", "3");
    }

    [Fact]
    public void ADatabaseAtTheBaselineScriptsVersion_NeedsNoDeletedStep() {
        var plan = MigrationPlanner.Build(ScriptCatalog("B2", "V3"),
            [Row(1, "sql", "1", "applied"), Row(2, "sql", "2", "applied")]);

        plan.Errors.Should().BeEmpty();
        plan.PendingVersioned.Select(p => p.Version!.Text).Should().Equal("3");
    }

    [Fact]
    public void ADatabaseBehindTheBaselineScript_WhoseStepsWereDeleted_IsRefused() {
        var plan = MigrationPlanner.Build(ScriptCatalog("B2", "V3"), [Row(1, "sql", "1", "applied")]);

        plan.Errors.Should().ContainSingle().Which.Message.Should().Contain("ends at version 1")
            .And.Contain("B2__s.sql").And.Contain("no longer holds the steps");
    }

    [Fact]
    public void ADatabaseWithOnlyRepeatableRows_IsBehindABaselineScriptWithoutSteps() {
        var plan = MigrationPlanner.Build(ScriptCatalog("B2", "V3", "R"), [Row(1, "sql", null, "applied", "c")]);

        plan.Errors.Should().ContainSingle().Which.Message.Should().Contain("(none)");
    }

    private static MigrationPlan OnEntityFramework(MigrationStepCatalog steps, string[] applied, params string[] knownElsewhere) {
        var baseline = MigrationPlanner.FindAdoptable(steps)!;
        return MigrationPlanner.BuildOnEntityFramework(steps, baseline, new EntityFrameworkHistory(applied.ToHashSet(),
            MigrationPlanner.EntityFrameworkMigrationsOf(baseline).Concat(steps.Versioned.Select(p => p.Step.Name))
                .Concat(knownElsewhere).ToHashSet()));
    }

    /// <summary>The scripts of <see cref="ScriptCatalog"/>, where <c>B2</c> names the EF Core migrations 1_A and 2_B.</summary>
    private static MigrationStepCatalog AdoptableCatalog(params string[] scripts) {
        var catalog = ScriptCatalog(scripts);
        return catalog with {
            Baselines = [
                .. catalog.Baselines.Select(p => p.Version!.Text == "2"
                    ? p with { Step = Named((ScriptMigrationStep)p.Step, "1_A", "2_B") }
                    : p)
            ]
        };
    }

    private static ScriptMigrationStep Named(ScriptMigrationStep step, params string[] ids) {
        return new ScriptMigrationStep {
            ResourceName = step.ResourceName, ScriptName = step.ScriptName, Sql = step.Sql, ContentChecksum = step.ContentChecksum,
            NoTransaction = step.NoTransaction, ParsedVersion = step.ParsedVersion, ScriptDescription = step.ScriptDescription,
            IsBaseline = step.IsBaseline, EntityFrameworkMigrations = ids
        };
    }

    [Fact]
    public void Spec0012_FR020_WhatEfCoreMigratedToTheBaselineScriptsState_IsRecordedAndNotBuiltAgain() {
        var plan = OnEntityFramework(AdoptableCatalog("B2", "V3", "R"), ["2_B", "1_A"]);

        plan.Errors.Should().BeEmpty();
        plan.AdoptsBaseline.Should().BeTrue();
        plan.Pending.Select(p => p.Step.Name).Should().Equal("B2__s.sql", "V3__s.sql", "R__s.sql");
    }

    [Theory]
    [InlineData("1_A", "did not run '2_B'")]
    [InlineData("1_A,2_B,3_C", "does not know '3_C'")]
    [InlineData("0_Combined", "did not run '1_A', '2_B'")]
    public void Spec0012_FR021_AnyDifferenceToWhatEfCoreRan_IsRefusedByName(string applied, string reason) {
        var plan = OnEntityFramework(AdoptableCatalog("B2", "V3", "R"), applied.Split(','));

        plan.Pending.Should().BeEmpty();
        plan.Errors.Should().ContainSingle().Which.Message.Should().Contain("B2__s.sql").And.Contain(reason);
    }

    [Fact]
    public void Spec0012_FR022_WhenEfCoreRanOnlyWhatOtherStreamsKnow_TheDatabaseIsNewToThisStream() {
        var plan = OnEntityFramework(AdoptableCatalog("B2", "V3"), ["1_Other"], "1_Other");

        plan.Errors.Should().BeEmpty();
        plan.AdoptsBaseline.Should().BeFalse();
        plan.PendingBaseline!.Step.Name.Should().Be("B2__s.sql");
    }

    [Fact]
    public void Spec0012_FR020_ANewerBaselineScriptWithoutIds_DoesNotHideTheOneThatNamesThem() {
        var held = OnEntityFramework(AdoptableCatalog("B2", "V3", "V4", "B4", "V5"), ["1_A", "2_B"]);
        held.Errors.Should().BeEmpty();
        held.AdoptsBaseline.Should().BeTrue();
        held.Pending.Select(p => p.Step.Name).Should().Equal("B2__s.sql", "V3__s.sql", "V4__s.sql", "V5__s.sql");

        var deleted = OnEntityFramework(AdoptableCatalog("B2", "B4", "V5"), ["1_A", "2_B"]);
        deleted.Errors.Should().ContainSingle().Which.Message.Should().Contain("B4__s.sql").And.Contain("no longer holds the steps");
    }

    [Fact]
    public void ARecordedBaselineScript_SkipsWhatItStandsFor_AndItsChecksumIsNeverCompared() {
        var plan = MigrationPlanner.Build(ScriptCatalog("B2", "V3"), [Row(1, "sql", "2", "baseline", "other")]);

        plan.Errors.Should().BeEmpty();
        plan.PendingBaseline.Should().BeNull();
        plan.PendingVersioned.Select(p => p.Version!.Text).Should().Equal("3");
    }

    [Fact]
    public void ARecordedVersionAboveEveryStepOfThePlan_IsAhead() {
        var plan = MigrationPlanner.Build(Catalog("1", "2"),
            [Row(1, "code", "1", "applied"), Row(2, "code", "2", "applied"), Row(3, "code", "3", "applied")]);

        plan.Ahead!.Version.Should().Be("3");
        plan.NewestKnown!.Text.Should().Be("2");
        plan.Errors.Should().BeEmpty("the runner decides about a downgrade by its policy");
    }

    [Theory]
    [InlineData("baseline")]
    [InlineData("satisfied")]
    public void ABaselineOrSatisfiedRowAboveThePlan_IsAheadToo(string outcome) {
        var plan = MigrationPlanner.Build(Catalog("1"), [Row(1, "code", "1", "applied"), Row(2, "code", "5", outcome)]);

        plan.Ahead!.Version.Should().Be("5");
    }

    [Fact]
    public void AFailedRowAboveThePlan_IsNotAhead_ItBlocksAsAFailedRow() {
        var plan = MigrationPlanner.Build(Catalog("1"), [Row(1, "code", "1", "applied"), Row(2, "sql", "2", "failed")]);

        plan.Ahead.Should().BeNull();
        plan.FailedRows.Should().ContainSingle().Which.Version.Should().Be("2");
    }

    [Fact]
    public void DeletedOrSquashedStepsBelowTheNewestKnownVersion_AreNotAhead() {
        MigrationPlanner.Build(Catalog("3"), [Row(1, "code", "1", "applied"), Row(2, "code", "2", "applied")])
            .Ahead.Should().BeNull("versions 1 and 2 are steps the plan deleted");
        MigrationPlanner.Build(ScriptCatalog("B2", "V3"), [Row(1, "sql", "1", "applied"), Row(2, "sql", "2", "applied")])
            .Ahead.Should().BeNull("versions 1 and 2 were squashed into the baseline script");
    }

    [Fact]
    public void ABaselineScriptCountsAsAVersionThePlanKnows() {
        MigrationPlanner.Build(ScriptCatalog("B3"), [Row(1, "sql", "3", "applied")]).Ahead.Should().BeNull();

        var plan = MigrationPlanner.Build(ScriptCatalog("B3"), [Row(1, "sql", "3", "applied"), Row(2, "sql", "4", "applied")]);
        plan.Ahead!.Version.Should().Be("4");
        plan.NewestKnown!.Text.Should().Be("3");
    }

    [Fact]
    public void AStreamWithoutVersionedSteps_IsAheadOfAnyRecordedVersion_ButNotOfRepeatableRows() {
        var ahead = MigrationPlanner.Build(Catalog(), [Row(1, "code", "1", "applied")]);
        ahead.Ahead!.Version.Should().Be("1");
        ahead.NewestKnown.Should().BeNull();

        MigrationPlanner.Build(ScriptCatalog("R"), [Row(1, "sql", null, "applied", "cR")]).Ahead.Should().BeNull();
    }

    [Fact]
    public void CodeVersionsThatAreNotNumeric_AreCatalogErrors() {
        Catalog("v1").Errors.Should().ContainSingle().Which.Message.Should().Contain("invalid Version");
    }
}
