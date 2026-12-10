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
