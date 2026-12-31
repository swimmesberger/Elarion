using AwesomeAssertions;
using Elarion.Migrations;
using Xunit;

namespace Elarion.Tests.Migrations;

public sealed class MigrationScriptDiscoveryTests {
    /// <summary>The scenario scripts embedded under <c>Migrations/Scripts/</c>.</summary>
    internal const string ScriptPrefix = "Elarion.Tests.Migrations.Scripts.";

    [Fact]
    public void DiscoversVersionedAndRepeatableScripts_Sorted() {
        var set = Discover("Basic.");

        set.Errors.Should().BeEmpty();
        set.Versioned.Select(s => s.Version!).Should().Equal("1", "2");
        set.Versioned.Select(s => s.ScriptName).Should().Equal("V1__create_customers.sql", "V2__add_email.sql");
        set.Versioned[0].Description.Should().Be("create customers");
        set.Repeatable.Should().ContainSingle().Which.ScriptName.Should().Be("R__customer_view.sql");
        set.Versioned.Should().OnlyContain(s => !s.NoTransaction && s.UseTransaction);
    }

    [Fact]
    public void ChecksumIsStableAcrossLineEndingsAndBom() {
        const string content = "SELECT 1;\nSELECT 2;\n";
        var lf = MigrationChecksum.Compute(MigrationChecksum.Normalize(content));
        var crlf = MigrationChecksum.Compute(MigrationChecksum.Normalize(content.Replace("\n", "\r\n")));
        var bom = MigrationChecksum.Compute(MigrationChecksum.Normalize("\uFEFF" + content));

        crlf.Should().Be(lf);
        bom.Should().Be(lf);
        MigrationChecksum.Compute(MigrationChecksum.Normalize("SELECT 3;\n")).Should().NotBe(lf);
    }

    [Fact]
    public void ParsesNoTransactionDirective() {
        var set = Discover("NoTx.");

        set.Errors.Should().BeEmpty();
        set.Versioned.Single(s => s.Version! == "2").NoTransaction.Should().BeTrue();
        set.Versioned.Single(s => s.Version! == "1").NoTransaction.Should().BeFalse();
    }

    [Fact]
    public void DirectiveBelowTheLeadingCommentBlockIsIgnored() {
        MigrationScriptDiscovery
            .TryParseDirectives("SELECT 1;\n-- elarion: no-transaction\n", out var noTransaction, out _, out _)
            .Should().BeTrue();
        noTransaction.Should().BeFalse();
    }

    [Fact]
    public void Spec0012_FR019_ABaselineScriptNamesTheEfCoreMigrationsItStandsFor() {
        MigrationScriptDiscovery.TryParseDirectives(
                "-- elarion: ef-migration 20260101000100_First\n-- elarion: ef-migration 20260101000200_Second\n\n-- a dump\nSELECT 1;",
                out _, out var ids, out _)
            .Should().BeTrue();
        ids.Should().Equal("20260101000100_First", "20260101000200_Second");

        MigrationScriptDiscovery.TryParseDirectives("-- elarion: ef-migration\nSELECT 1;", out _, out _, out var error)
            .Should().BeFalse();
        error.Should().Contain("unknown directive");
    }

    [Fact]
    public void Spec0012_FR019_AnyOtherScriptThatNamesEfCoreMigrations_FailsClosed() {
        var set = Discover("EfMigrationsInVersioned.");

        set.Errors.Should().ContainSingle().Which.Message.Should().Contain("V1__first.sql").And.Contain("ef-migration");
    }

    [Fact]
    public void UnknownDirectiveFailsClosed() {
        var set = Discover("BadDirective.");

        set.Errors.Should().ContainSingle().Which.Message.Should().Contain("no-transactoin");
    }

    [Fact]
    public void MalformedScriptNameFailsClosed_NamingTheResource() {
        var set = Discover("Malformed.");

        set.Errors.Should().ContainSingle();
        set.Errors[0].Message.Should().Contain("X__oops.sql");
    }

    [Fact]
    public void DuplicateVersionsFail_IncludingTrailingZeroEquivalence() {
        var catalog = MigrationStepCatalog.Build(
            [new ScriptStepSource([new MigrationScriptSource(typeof(MigrationScriptDiscoveryTests).Assembly, ScriptPrefix + "Duplicate.")])],
            EmptyServiceProvider.Instance);

        catalog.Errors.Should().ContainSingle().Which.Message.Should().Contain("Duplicate migration version 1");
    }

    [Theory]
    [InlineData("V1__init.sql", "1", "init", false, false)]
    [InlineData("V1_2__add_users.sql", "1.2", "add users", false, false)]
    [InlineData("V20260713093000__add_devices.sql", "20260713093000", "add devices", false, false)]
    [InlineData("R__customer_view.sql", null, "customer view", true, false)]
    [InlineData("B20260713093000__baseline.sql", "20260713093000", "baseline", false, true)]
    public void ParsesScriptNames(string scriptName, string? version, string description, bool repeatable,
        bool baseline) {
        MigrationScriptDiscovery
            .TryParseScriptName(scriptName, out var parsed, out var parsedDescription, out var isBaseline, out _)
            .Should().BeTrue();
        (parsed?.Text).Should().Be(version);
        parsedDescription.Should().Be(description);
        (parsed is null).Should().Be(repeatable);
        isBaseline.Should().Be(baseline);
    }

    [Theory]
    [InlineData("V__missing.sql")]
    [InlineData("V1.sql")]
    [InlineData("V1__.sql")]
    [InlineData("R__.sql")]
    [InlineData("Vx__desc.sql")]
    [InlineData("B__missing.sql")]
    [InlineData("B1__.sql")]
    [InlineData("notes.sql")]
    public void RejectsMalformedScriptNames(string scriptName) {
        MigrationScriptDiscovery.TryParseScriptName(scriptName, out _, out _, out _, out var error).Should().BeFalse();
        error.Should().Contain(scriptName);
    }

    [Fact]
    public void DiscoversABaselineScript_WithoutPgDumpsClientLines_ButChecksummedAsTheFileIs() {
        var set = Discover("BaselinePruned.");

        set.Errors.Should().BeEmpty();
        var baseline = set.Versioned.Single(s => s.IsBaseline);
        baseline.ScriptName.Should().Be("B2__baseline.sql");
        baseline.Version.Should().Be("2");
        baseline.UseTransaction.Should().BeTrue();
        baseline.Sql.Should().NotContain("\\restrict").And.NotContain("\\unrestrict").And.Contain("CREATE TABLE public.mig_orders");

        var file = MigrationChecksum.Normalize(ReadResource("BaselinePruned.B2__baseline.sql"));
        file.Should().Contain("\\restrict ");
        baseline.ContentChecksum.Should().Be(MigrationChecksum.Compute(file));
    }

    [Fact]
    public void BaselineScriptWithNoTransactionDirective_FailsClosed() {
        var set = Discover("BaselineNoTx.");

        set.Errors.Should().ContainSingle().Which.Message.Should().Contain("B1__no_transaction.sql")
            .And.Contain("no-transaction");
    }

    [Fact]
    public void BaselineScriptWithAnotherClientCommand_FailsClosedNamingTheLine() {
        var set = Discover("BaselineClientLine.");

        set.Errors.Should().ContainSingle().Which.Message.Should().Contain("B1__client_line.sql")
            .And.Contain("line 2").And.Contain("\\connect");
    }

    [Fact]
    public void ABaselineScriptMayShareTheVersionOfAStep_ButNotOfAnotherBaselineScript() {
        Catalog("BaselineAdded.").Errors.Should().BeEmpty();

        Catalog("BaselineDuplicate.").Errors.Should().ContainSingle().Which.Message.Should()
            .Contain("Duplicate baseline script version 1").And.Contain("B1__first.sql").And.Contain("B1__second.sql");
    }

    private static MigrationStepCatalog Catalog(string scenario) {
        return MigrationStepCatalog.Build(
            [new ScriptStepSource([new MigrationScriptSource(typeof(MigrationScriptDiscoveryTests).Assembly, ScriptPrefix + scenario)])],
            EmptyServiceProvider.Instance);
    }

    private static string ReadResource(string name) {
        using var stream = typeof(MigrationScriptDiscoveryTests).Assembly.GetManifestResourceStream(ScriptPrefix + name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>The scripts of one scenario, split the way the plan orders them.</summary>
    internal sealed record ScriptSet(
        IReadOnlyList<ScriptMigrationStep> Versioned,
        IReadOnlyList<ScriptMigrationStep> Repeatable,
        IReadOnlyList<MigrationValidationError> Errors);

    internal static ScriptSet Discover(string scenario) {
        var set = MigrationScriptDiscovery.Discover([
            new MigrationScriptSource(typeof(MigrationScriptDiscoveryTests).Assembly, ScriptPrefix + scenario)
        ]);
        var scripts = set.Steps.Cast<ScriptMigrationStep>().ToList();
        return new ScriptSet(
            scripts.Where(s => s.ParsedVersion is not null).OrderBy(s => s.ParsedVersion).ToList(),
            scripts.Where(s => s.ParsedVersion is null).OrderBy(s => s.ScriptName, StringComparer.Ordinal).ToList(),
            set.Errors);
    }
}
