using System.Reflection;
using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Tests.Migrations.StreamSteps.Billing;
using Elarion.Tests.Migrations.StreamSteps.Contacts;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The streams of one plan (ADR-0143, spec 0016) without a database: their order, where their histories live, the
/// streams' own checks, and which stream a step belongs to.
/// </summary>
public sealed class MigrationStreamSetTests {
    private const string History = "elarion_schema_history";
    private const string StepsNamespace = "Elarion.Tests.Migrations.StreamSteps";
    private static readonly Assembly Tests = typeof(MigrationStreamSetTests).Assembly;

    private static MigrationStream Stream(string name, params string[] dependsOn) {
        return new MigrationStream { Name = name, Schema = name.ToLowerInvariant(), DependsOn = dependsOn };
    }

    private static MigrationStreamSet Create(params MigrationStream[] streams) {
        return MigrationStreamSet.Create(streams, History);
    }

    [Fact]
    public void Streams_RunInDependencyOrder_TiesByName_TheApplicationsLast() {
        var set = Create(Stream("Billing", "Contacts"), Stream("Contacts"), Stream("Audit"), Stream("Zeta", "NotAStream"));

        set.Ordered.Select(s => s.Name).Should().Equal("Audit", "Contacts", "Billing", "Zeta", null);
    }

    [Fact]
    public void StreamsThatDependOnEachOther_RunByName() {
        var set = Create(Stream("B", "A"), Stream("A", "B"), Stream("C", "A"));

        set.Ordered.Select(s => s.Name).Should().Equal("A", "B", "C", null);
    }

    // ADR-0319: what they create is there for every other stream, whatever it is called and whatever it declares.
    [Fact]
    public void AStreamThatRunsFirst_ComesBeforeEveryOther_InDependencyOrderAmongThemselves() {
        var set = Create(Stream("Audit"), Stream("Search", "Folding") with { RunsFirst = true },
            Stream("Folding", "Audit") with { RunsFirst = true }, Stream("Billing", "Search"));

        set.Ordered.Select(s => s.Name).Should().Equal("Folding", "Search", "Audit", "Billing", null);
    }

    [Fact]
    public void AModuleStream_KeepsItsHistoryInItsSchema_TheApplicationsWhereTheConnectionPoints() {
        var set = Create(Stream("Contacts"), new MigrationStream { Name = "Store", HistoryTableName = "store_history" });

        set.Find("Contacts").Location.Should().Be(new MigrationHistoryLocation { Schema = "contacts", TableName = History });
        set.Find("Store").Location.Should().Be(new MigrationHistoryLocation { TableName = "store_history" });
        set.Find(null).Location.Should().Be(new MigrationHistoryLocation { TableName = History });
    }

    [Fact]
    public void TwoStreamsWithOneHistory_AreRefused() {
        var sharedSchema = () => Create(Stream("A"), new MigrationStream { Name = "B", Schema = "a" });
        var theApplications = () => Create(new MigrationStream { Name = "C" });

        sharedSchema.Should().Throw<MigrationException>()
            .WithMessage("*'B' keeps its history in a.elarion_schema_history, where stream 'A' keeps its own*");
        theApplications.Should().Throw<MigrationException>()
            .WithMessage("*'C' keeps its history in elarion_schema_history, where the application's stream*");
    }

    [Fact]
    public void AStreamNamedTwice_OrWithASchemaThatIsNoPlainIdentifier_IsRefused() {
        var twice = () => Create(Stream("A"), new MigrationStream { Name = "A", Schema = "other" });
        var badSchema = () => Create(new MigrationStream { Name = "A", Schema = "a; DROP TABLE x" });

        twice.Should().Throw<MigrationException>().WithMessage("*'A' is declared twice*");
        badSchema.Should().Throw<MigrationException>().WithMessage("*'a; DROP TABLE x', which is not a plain identifier*");
    }

    [Fact]
    public void AnUnknownStream_IsRefusedByName() {
        var find = () => Create(Stream("Contacts")).Find("Billing");

        find.Should().Throw<MigrationException>().WithMessage("No migration stream is named 'Billing'*'Contacts'*");
    }

    [Fact]
    public void AStep_BelongsToTheStreamWhoseScopeContainsIt_TheLongestNamespaceWinning() {
        var set = Create(
            Stream("Outer") with { Scopes = [new MigrationStreamScope(Tests, StepsNamespace)] },
            Stream("Contacts") with { Scopes = [new MigrationStreamScope(Tests, StepsNamespace + ".Contacts")] });

        Of(set, Code(new ContactsStep("1"))).Should().Be("Contacts");
        Of(set, Code(new BillingStep("1"))).Should().Be("Outer");
        Of(set, Script(Tests, StepsNamespace + ".Contacts.V1__people.sql")).Should().Be("Contacts");
        Of(set, Script(Tests, StepsNamespace + "Elsewhere.V1__people.sql")).Should().BeNull();
        Of(set, Script(null, StepsNamespace + ".Contacts.V1__people.sql")).Should().BeNull();
        Of(set, new OwnedStep(typeof(string))).Should().BeNull();
    }

    [Fact]
    public void AWholeAssemblyScope_TakesEveryStepOfItsAssembly() {
        var set = Create(Stream("Part") with { Scopes = [new MigrationStreamScope(Tests)] });

        Of(set, Code(new BillingStep("1"))).Should().Be("Part");
        Of(set, Script(Tests, "Any.Resource.V1__x.sql")).Should().Be("Part");
        Of(set, new OwnedStep(typeof(MigrationRunner))).Should().BeNull();
    }

    [Fact]
    public void TwoStreamsClaimingAStepEqually_IsAProblem() {
        var set = Create(
            Stream("A") with { Scopes = [new MigrationStreamScope(Tests, StepsNamespace)] },
            Stream("B") with { Scopes = [new MigrationStreamScope(Tests, StepsNamespace)] });

        set.StreamOf(Code(new ContactsStep("1")), out var conflict).Should().BeNull();
        conflict!.Message.Should().Contain("both stream 'A' and stream 'B'");
    }

    [Fact]
    public void AnEqualClaim_IsNoProblem_WhenALongerNamespaceClaimsTheStep() {
        // The tie is seen first, by name; the longer scope that comes after it still wins.
        var set = Create(
            Stream("A") with { Scopes = [new MigrationStreamScope(Tests, StepsNamespace)] },
            Stream("B") with { Scopes = [new MigrationStreamScope(Tests, StepsNamespace)] },
            Stream("C") with { Scopes = [new MigrationStreamScope(Tests, StepsNamespace + ".Contacts")] });

        Of(set, Code(new ContactsStep("1"))).Should().Be("C");
    }

    [Fact]
    public void Versions_AreUniqueWithinAStream_NotAcrossStreams() {
        var set = Create(
            Stream("Contacts") with { Scopes = [new MigrationStreamScope(Tests, StepsNamespace + ".Contacts")] },
            Stream("Billing", "Contacts") with { Scopes = [new MigrationStreamScope(Tests, StepsNamespace + ".Billing")] });

        var distinct = MigrationCatalog.Build(
            [new CodeMigrationStepSource([new ContactsStep("1"), new BillingStep("1"), new BillingStep("2")])],
            set, EmptyServiceProvider.Instance);
        var twice = MigrationCatalog.Build(
            [new CodeMigrationStepSource([new ContactsStep("1"), new ContactsStep("1")])],
            set, EmptyServiceProvider.Instance);

        distinct.Errors.Should().BeEmpty();
        distinct.Streams.Select(s => (s.Definition.Name, s.Steps.Versioned.Count))
            .Should().Equal(("Contacts", 1), ("Billing", 2), (null, 0));
        distinct.Streams[1].Steps.Versioned.Should().OnlyContain(p => p.Stream == "Billing");
        twice.Errors.Should().ContainSingle().Which.Should().Match<MigrationValidationError>(e =>
            e.Stream == "Contacts" && e.Message.Contains("in migration stream 'Contacts'"));
    }

    private static string? Of(MigrationStreamSet set, MigrationStep step) {
        var stream = set.StreamOf(step, out var conflict);
        conflict.Should().BeNull();
        return stream;
    }

    private static MigrationStep Code(ICodeMigration migration) {
        return new CodeMigrationStepSource([migration]).Discover(EmptyServiceProvider.Instance).Steps.Single();
    }

    private static MigrationStep Script(Assembly? assembly, string resourceName) {
        return new ScriptMigrationStep {
            ResourceName = resourceName,
            SourceAssembly = assembly,
            ScriptName = "V1__people.sql",
            Sql = "SELECT 1;",
            ContentChecksum = "c",
            NoTransaction = false,
            ParsedVersion = null,
            ScriptDescription = "people"
        };
    }

    private sealed class OwnedStep(Type owner) : MigrationStep {
        public override string Kind => "test";

        public override string Name => "owned";

        public override string? Version => "1";

        public override string Description => "owned";

        public override Type OwnerType => owner;

        public override Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
            return Task.CompletedTask;
        }
    }
}
