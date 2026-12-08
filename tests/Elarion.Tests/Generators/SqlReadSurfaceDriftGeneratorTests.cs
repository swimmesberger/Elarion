using AwesomeAssertions;
using Elarion.Generators;
using Elarion.Migrations;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// The drift check of a read of another module's read surface (ADR-0171): Billing publishes the view
/// <c>billing.invoices</c>, Reporting reads it through a record, a record from the schema and fixed-text statements.
/// While the schema snapshot is current, a change of the view (gone, a column gone, renamed, of another type) fails the
/// reader's build with the existing errors; where the check would switch off, a read of another module's surface is an
/// error (ELSQL043, ELSQL044) or, without any snapshot, one warning (ELSQL045). The snapshots are written by
/// <see cref="SchemaSnapshot"/> itself, with the descriptions <c>db snapshot</c> would record.
/// </summary>
public sealed class SqlReadSurfaceDriftGeneratorTests {
    private const string BillingScript = "CREATE SCHEMA billing;\n";
    private const string ViewScript = "CREATE OR REPLACE VIEW billing.invoices AS SELECT 1;\n";
    private const string SelectByCustomer = "SELECT id, customer, amount FROM billing.invoices WHERE customer = @p0";
    private const string SelectStarById = "SELECT * FROM billing.invoices WHERE id = @p0";

    private const string Billing =
        """
        namespace Acme.Billing;

        [Elarion.Abstractions.Modules.AppModule("Billing", Schema = "billing")]
        [Elarion.Abstractions.Modules.ReadSurface("billing.invoices")]
        public static partial class BillingModule;
        """;

    private const string Reporting =
        """
        #nullable enable
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Sql;

        namespace Acme.Reporting;

        [Elarion.Abstractions.Modules.AppModule("Reporting", Schema = "reporting")]
        public static partial class ReportingModule;

        [SqlRecord("billing.invoices")]
        public sealed partial record InvoiceRow {
            public required Guid Id { get; init; }
            public required string Customer { get; init; }
            public required decimal Amount { get; init; }
        }

        public static class InvoiceQueries {
            public static Task<List<InvoiceRow>> ByCustomer(ISqlSession db, string customer, CancellationToken ct) =>
                db.QueryAsync<InvoiceRow>($"{InvoiceRow.Select} WHERE customer = {customer}", ct);

            public static Task<List<InvoiceRow>> ById(ISqlSession db, Guid id, CancellationToken ct) =>
                db.QueryAsync<InvoiceRow>($"SELECT * FROM billing.invoices WHERE id = {id}", ct);
        }
        """;

    // A record from the schema over the view, and code that uses its generated properties. A view's columns are nullable
    // in the snapshot (PostgreSQL knows no NOT NULL of a view column), so its properties are too.
    private const string ReportingFromSchema =
        """
        #nullable enable
        using Elarion.Sql;

        namespace Acme.Reporting;

        [Elarion.Abstractions.Modules.AppModule("Reporting", Schema = "reporting")]
        public static partial class ReportingModule;

        [SqlRecord("billing.invoices", FromSchema = true)]
        public sealed partial record InvoiceView;

        public static class InvoiceTotals {
            public static decimal? Total(InvoiceView invoice) => invoice.Amount;

            public static string? Who(InvoiceView invoice) => invoice.Customer;
        }
        """;

    public enum ViewChange {
        None,
        ViewGone,
        ColumnGone,
        ColumnRenamed,
        TypeChanged
    }

    [Fact]
    public void ACurrentSnapshot_ChecksTheReadsOfAnotherModulesSurface_WithoutAnError() {
        Generate([Billing, Reporting], Snapshot(ViewChange.None)).Diagnostics.Should().BeEmpty();
        Compile([Billing, ReportingFromSchema], ViewChange.None).Should().BeEmpty();
    }

    [Theory]
    [InlineData(ViewChange.ViewGone, "ELSQL021", "ELSQL037", "ELSQL037")]
    [InlineData(ViewChange.ColumnGone, "ELSQL022", "ELSQL037", "ELSQL038")]
    [InlineData(ViewChange.ColumnRenamed, "ELSQL022", "ELSQL037", "ELSQL038")]
    [InlineData(ViewChange.TypeChanged, "ELSQL023", "ELSQL039", "ELSQL039")]
    public void AChangeOfTheView_FailsTheReadersBuild(ViewChange change, string record, string byCustomer, string star) {
        var diagnostics = Generate([Billing, Reporting], Snapshot(change), Scripts(change)).Diagnostics;

        diagnostics.Should().OnlyContain(d => d.Severity == DiagnosticSeverity.Error);
        diagnostics.Should().Contain(d => d.Id == record && d.GetMessage().Contains("InvoiceRow"));
        StatementIds(diagnostics, "customer = {customer}").Should().Contain(byCustomer);
        StatementIds(diagnostics, "id = {id}").Should().Contain(star);
    }

    [Theory]
    [InlineData(ViewChange.ViewGone, "ELSQL021")]
    [InlineData(ViewChange.ColumnGone, "CS1061")]
    [InlineData(ViewChange.ColumnRenamed, "CS1061")]
    [InlineData(ViewChange.TypeChanged, "CS0029")]
    public void AChangeOfTheView_BreaksTheCSharpThatUsesARecordFromTheSchema(ViewChange change, string error) {
        var errors = Compile([Billing, ReportingFromSchema], change);

        errors.Should().Contain(d => d.Id == error);
        if (change == ViewChange.ColumnGone)
            errors.Should().ContainSingle(d => d.Id == "CS1061").Which.GetMessage().Should().Contain("Amount");
        if (change == ViewChange.ColumnRenamed)
            errors.Should().ContainSingle(d => d.Id == "CS1061").Which.GetMessage().Should().Contain("Customer");
    }

    [Theory]
    [InlineData(SurfaceReference.Manifest)]
    [InlineData(SurfaceReference.Contracts)]
    public void APackagedReader_BuiltAgainstTheApplicationsSnapshot_FailsOnAChangeOfTheView(SurfaceReference kind) {
        var billing = kind == SurfaceReference.Manifest ? BillingImplementation() : BillingContracts();

        // The reader's project holds no Billing script; the snapshot it is pointed at is the application's.
        Generate([Reporting], Snapshot(ViewChange.None), [], [billing], snapshotPath: "/host/").Diagnostics
            .Should().BeEmpty();

        var diagnostics = Generate([Reporting], Snapshot(ViewChange.ColumnGone), [], [billing], snapshotPath: "/host/")
            .Diagnostics;
        diagnostics.Select(d => d.Id).Should().BeEquivalentTo(["ELSQL022", "ELSQL037", "ELSQL038"]);

        // Undescribed, the statements of the packaged reader are errors too: the surface is another module's.
        Generate([Reporting], Snapshot(ViewChange.None, statements: []), [], [billing], snapshotPath: "/host/")
            .Diagnostics.Select(d => d.Id).Should().Equal("ELSQL043", "ELSQL043");
    }

    [Fact]
    public void AnUndescribedStatement_OverAnotherModulesSurface_IsAnError_AndOtherwiseAWarning() {
        var diagnostics = Generate([Billing, Reporting], Snapshot(ViewChange.None, statements: [])).Diagnostics;
        diagnostics.Select(d => d.Id).Should().Equal("ELSQL043", "ELSQL043");
        diagnostics[0].Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostics[0].GetMessage().Should().Contain("'billing.invoices' on the read surface of module 'Billing'")
            .And.Contain("does not describe it");

        // The owner reads its own surface, and nobody publishes a relation of a schema without a surface.
        const string owner =
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Sql;

            namespace Acme.Billing.Reports;

            public static class BillingQueries {
                public static Task<long> Open(ISqlSession db, string status, CancellationToken ct) =>
                    db.ExecuteScalarAsync<long>($"SELECT count(*) FROM billing.invoices WHERE status = {status}", ct);
            }
            """;
        var other = Reporting.Replace("FROM billing.invoices WHERE id", "FROM audit.entries WHERE id");
        Generate([Billing, owner, other], Snapshot(ViewChange.None, statements: [])).Diagnostics.Select(d => d.Id)
            .Should().BeEquivalentTo(["ELSQL041", "ELSQL041", "ELSQL043"]);
    }

    [Fact]
    public void ASnapshotWithoutStatements_OrAnUnreadableOne_FailsAReadOfAnotherModulesSurface() {
        var none = Generate([Billing, Reporting], Snapshot(ViewChange.None, statements: null)).Diagnostics;
        none.Select(d => d.Id).Should().Equal("ELSQL043", "ELSQL043");
        none[0].GetMessage().Should().Contain("describes no statement");

        var unreadable = GenerateText([Billing, Reporting], "{ not json", Scripts(ViewChange.None)).Diagnostics;
        unreadable.Select(d => d.Id).Should().BeEquivalentTo(["ELSQL028", "ELSQL043", "ELSQL043", "ELSQL044"]);
        unreadable.Single(d => d.Id == "ELSQL044").GetMessage().Should().Contain("cannot be read");
        unreadable.Single(d => d.Id == "ELSQL028").Severity.Should().Be(DiagnosticSeverity.Warning);
    }

    [Fact]
    public void AStaleSnapshot_StaysAWarning_ForAReadOfAnotherModulesSurface() {
        // The view's script changed since the snapshot: 'db snapshot' needs the build, so nothing is checked.
        var scripts = Scripts(ViewChange.None).Append(("V3__billing_more.sql", "SELECT 1;\n")).ToList();
        Generate([Billing, Reporting], Snapshot(ViewChange.None, statements: []), scripts).Diagnostics
            .Select(d => d.Id).Should().Equal("ELSQL027");
        Compile([Billing, ReportingFromSchema], Snapshot(ViewChange.ViewGone), scripts, out var diagnostics);
        diagnostics.Select(d => d.Id).Should().BeEquivalentTo(["ELSQL027", "ELSQL030"]);
    }

    [Fact]
    public void TheBuildDbSnapshotRunsOn_FallsBackToTheWarnings() {
        var options = new RootNamespaceOptions(null, properties: new Dictionary<string, string> { ["ElarionSqlSnapshotBuild"] = "true" });

        Generate([Billing, Reporting], Snapshot(ViewChange.None, statements: []), options: options).Diagnostics
            .Select(d => d.Id).Should().Equal("ELSQL041", "ELSQL041");
        Generate([Billing, ReportingFromSchema], null, Scripts(ViewChange.None), options: options).Diagnostics
            .Select(d => d.Id).Should().Equal("ELSQL030");
    }

    [Fact]
    public void WithoutASnapshot_ARecordFromTheSchemaOverAnotherModulesSurface_IsAnError() {
        var diagnostic = Generate([Billing, ReportingFromSchema], null, Scripts(ViewChange.None)).Diagnostics
            .Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL044");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("has no schema snapshot");

        // In its owner's module it waits for the snapshot, as any record from the schema does.
        const string own =
            """
            using Elarion.Sql;

            namespace Acme.Billing.Reports;

            [SqlRecord("billing.invoices", FromSchema = true)]
            public sealed partial record InvoiceView;
            """;
        Generate([Billing, own], null, Scripts(ViewChange.None)).Diagnostics.Select(d => d.Id).Should().Equal("ELSQL030");
    }

    [Fact]
    public void WithoutASnapshot_ReadsOfAnotherModulesSurface_WarnOnce_AndAProjectWithoutSurfacesBuildsQuietly() {
        var diagnostic = Generate([Billing, Reporting], null, Scripts(ViewChange.None)).Diagnostics
            .Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL045");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage().Should().Contain("'billing.invoices'").And.Contain("ElarionSqlSchemaSnapshot");

        Generate([Reporting], null, []).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void ASqliteSnapshot_DescribesNoStatement_AndRequiresNone() {
        Generate([Billing, Reporting], Snapshot(ViewChange.None, statements: null, provider: "sqlite")).Diagnostics
            .Should().BeEmpty();
    }

    [Fact]
    public void AViewsColumnNullability_IsNotChecked() {
        // PostgreSQL keeps no NOT NULL for a view's column: the snapshot calls every one nullable, and a statement's
        // result column that reads a view has no nullability. A non-null property over it is neither ELSQL024 nor ELSQL040.
        var snapshot = Snapshot(ViewChange.None);
        snapshot.Tables.Single().Columns.Should().OnlyContain(column => column.Nullable);
        snapshot.Statements!.SelectMany(s => s.Columns).Should().OnlyContain(column => column.Nullable == null);

        Generate([Billing, Reporting], snapshot).Diagnostics.Should().BeEmpty();

        // The same columns as a table's are checked.
        var table = snapshot with {
            Tables = [snapshot.Tables.Single() with { Kind = SchemaTableKind.Table }],
            Statements = [.. snapshot.Statements!.Select(s => s with { Columns = [.. s.Columns.Select(c => c with { Nullable = true })] })]
        };
        Generate([Billing, Reporting], table).Diagnostics.Select(d => d.Id).Distinct()
            .Should().BeEquivalentTo(["ELSQL024", "ELSQL040"]);
    }

    [Fact]
    public void TheReadSurfacePipeline_IsReusedAfterAnIrrelevantEdit() {
        var source = Reporting.Replace("namespace Acme.Reporting;", "namespace Acme.Reporting {") + "\n}\n"
                     + Billing.Replace("namespace Acme.Billing;", "namespace Acme.Billing {") + "\n}\n";
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(new SqlRecordMapperGenerator(), source,
            "SqlReadSurfaces", "SqlRecordsChecked", "SqlStatementsChecked", "SqlReadSurfaceReads");
    }

    public enum SurfaceReference {
        Manifest,
        Contracts
    }

    // The diagnostics at the statement of Reporting whose text holds the hole: a diagnostic of a statement is at its line.
    private static IEnumerable<string> StatementIds(IEnumerable<Diagnostic> diagnostics, string hole) {
        var line = Reporting.Split('\n').ToList().FindIndex(text => text.Contains(hole, StringComparison.Ordinal));
        line.Should().BeGreaterThanOrEqualTo(0);
        return diagnostics.Where(d => d.Location.GetLineSpan().StartLinePosition.Line == line).Select(d => d.Id);
    }

    private static IReadOnlyList<(string Name, string Text)> Scripts(ViewChange change) {
        return change == ViewChange.None
            ? [("V1__billing.sql", BillingScript), ("V2__billing_invoices.sql", ViewScript)]
            : [("V1__billing.sql", BillingScript), ("V2__billing_invoices.sql", ViewScript), ("V3__billing_invoices_change.sql", ViewScript + "-- " + change + "\n")];
    }

    // The snapshot 'db snapshot' writes after the change, its statements described on the changed database.
    private static SchemaSnapshot Snapshot(ViewChange change) {
        return Snapshot(change, Described(change));
    }

    private static SchemaSnapshot Snapshot(ViewChange change, IReadOnlyList<SchemaStatement>? statements,
        string provider = "postgresql") {
        var columns = new List<SchemaColumn> {
            ViewColumn("id", "uuid"),
            ViewColumn(change == ViewChange.ColumnRenamed ? "customer_name" : "customer", "text"),
            ViewColumn("amount", change == ViewChange.TypeChanged ? "text" : "numeric"),
            ViewColumn("status", "text")
        };
        if (change == ViewChange.ColumnGone) columns.RemoveAt(2);

        return new SchemaSnapshot {
            Provider = provider,
            DefaultSchema = "public",
            Streams = [
                new SchemaSnapshotStream {
                    Name = "Billing",
                    Schema = "billing",
                    HistoryTable = "elarion_schema_history",
                    Steps = [
                        .. Scripts(change).Select((script, index) =>
                            new SchemaSnapshotStep("sql", (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                                script.Name, Checksum(script.Text)))
                    ]
                }
            ],
            Tables = change == ViewChange.ViewGone
                ? [new SchemaTable { Schema = "billing", Name = "invoice_rows", Columns = columns }]
                : [new SchemaTable { Schema = "billing", Name = "invoices", Kind = SchemaTableKind.View, Columns = columns }],
            Statements = statements
        };

        static SchemaColumn ViewColumn(string name, string type) {
            return new SchemaColumn { Name = name, Type = type, Nullable = true };
        }
    }

    private static IReadOnlyList<SchemaStatement> Described(ViewChange change) {
        return change switch {
            ViewChange.ViewGone => [
                Refused(SelectByCustomer, "42P01", "relation \"billing.invoices\" does not exist"),
                Refused(SelectStarById, "42P01", "relation \"billing.invoices\" does not exist")
            ],
            ViewChange.ColumnGone => [
                Refused(SelectByCustomer, "42703", "column \"amount\" does not exist"),
                Read(SelectStarById, ("id", "uuid"), ("customer", "text"), ("status", "text"))
            ],
            ViewChange.ColumnRenamed => [
                Refused(SelectByCustomer, "42703", "column \"customer\" does not exist"),
                Read(SelectStarById, ("id", "uuid"), ("customer_name", "text"), ("amount", "numeric"), ("status", "text"))
            ],
            ViewChange.TypeChanged => [
                Read(SelectByCustomer, ("id", "uuid"), ("customer", "text"), ("amount", "text")),
                Read(SelectStarById, ("id", "uuid"), ("customer", "text"), ("amount", "text"), ("status", "text"))
            ],
            _ => [
                Read(SelectByCustomer, ("id", "uuid"), ("customer", "text"), ("amount", "numeric")),
                Read(SelectStarById, ("id", "uuid"), ("customer", "text"), ("amount", "numeric"), ("status", "text"))
            ]
        };

        static SchemaStatement Refused(string text, string code, string message) {
            return new SchemaStatement { Text = text, Error = new SchemaStatementError(code, message) };
        }

        // A result column that reads a view: its origin is the view's column, whose nullability PostgreSQL does not know.
        static SchemaStatement Read(string text, params (string Name, string Type)[] columns) {
            return new SchemaStatement {
                Text = text,
                Parameters = [text.Contains("customer = ") ? "text" : "uuid"],
                Columns = [
                    .. columns.Select(c => new SchemaStatementColumn {
                        Name = c.Name, Type = c.Type, Nullable = null, Table = "billing.invoices", Column = c.Name
                    })
                ]
            };
        }
    }

    private static MetadataReference BillingImplementation() {
        return Image(Billing, "Acme.Billing", [new ModuleReadManifestGenerator()]);
    }

    private static MetadataReference BillingContracts() {
        return Image(
            """
            [assembly: Elarion.Abstractions.Modules.ModuleContracts("Billing")]
            [assembly: Elarion.Abstractions.Modules.ReadSurface("billing.invoices")]
            """, "Acme.Billing.Contracts", []);
    }

    private static MetadataReference Image(string source, string assemblyName, IIncrementalGenerator[] generators) {
        var compilation = CSharpCompilation.Create(assemblyName, [CSharpSyntaxTree.ParseText(source, ParseOptions)],
            CreateMetadataReferences(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        CSharpGeneratorDriver.Create(generators.Select(static g => g.AsSourceGenerator()), parseOptions: ParseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, TestContext.Current.CancellationToken);

        using var stream = new MemoryStream();
        output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken).Success.Should().BeTrue();
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private static GeneratorDriverRunResult Generate(string[] sources, SchemaSnapshot? snapshot,
        IReadOnlyList<(string Name, string Text)>? scripts = null, MetadataReference[]? references = null,
        string snapshotPath = "/app/", AnalyzerConfigOptionsProvider? options = null) {
        return GenerateText(sources, snapshot?.ToJson(), scripts ?? Scripts(ViewChange.None), references, snapshotPath, options);
    }

    private static GeneratorDriverRunResult GenerateText(string[] sources, string? snapshot,
        IReadOnlyList<(string Name, string Text)> scripts, MetadataReference[]? references = null,
        string snapshotPath = "/app/", AnalyzerConfigOptionsProvider? options = null) {
        return Driver(snapshot, scripts, snapshotPath, options)
            .RunGenerators(CreateCompilation(sources, references ?? []), TestContext.Current.CancellationToken)
            .GetRunResult();
    }

    // The generator's and the compiler's errors of the reader's build after the change.
    private static IReadOnlyList<Diagnostic> Compile(string[] sources, ViewChange change) {
        return Compile(sources, Snapshot(change), Scripts(change), out _);
    }

    private static IReadOnlyList<Diagnostic> Compile(string[] sources, SchemaSnapshot snapshot,
        IReadOnlyList<(string Name, string Text)> scripts, out IReadOnlyList<Diagnostic> generatorDiagnostics) {
        Driver(snapshot.ToJson(), scripts, "/app/", null).RunGeneratorsAndUpdateCompilation(
            CreateCompilation(sources, []), out var output, out var diagnostics, TestContext.Current.CancellationToken);
        generatorDiagnostics = diagnostics;
        return [
            .. diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error),
            .. output.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error)
        ];
    }

    private static GeneratorDriver Driver(string? snapshot, IReadOnlyList<(string Name, string Text)> scripts,
        string snapshotPath, AnalyzerConfigOptionsProvider? options) {
        var files = new List<AdditionalText>();
        if (snapshot is not null) files.Add(new InMemoryText(snapshotPath + SchemaSnapshot.FileName, snapshot));
        foreach (var (name, content) in scripts)
            files.Add(new InMemoryText("/app/Migrations/" + name, content));

        return CSharpGeneratorDriver.Create([new SqlRecordMapperGenerator().AsSourceGenerator()], files, ParseOptions, options);
    }

    private static CSharpCompilation CreateCompilation(string[] sources, MetadataReference[] references) {
        return CSharpCompilation.Create(
            "Acme.Reporting",
            sources.Select(source => CSharpSyntaxTree.ParseText(source, ParseOptions)),
            CreateMetadataReferences().Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        trustedPlatformAssemblies.Should().NotBeNull();

        return [
            .. trustedPlatformAssemblies!
                .Split(Path.PathSeparator)
                .Select(path => SharedMetadataReferences.FromFile(path)),
            SharedMetadataReferences.FromFile(typeof(Sql.SqlRecordAttribute).Assembly.Location),
            SharedMetadataReferences.FromFile(typeof(Elarion.Paging.SortKeySet).Assembly.Location),
            SharedMetadataReferences.FromFile(typeof(Elarion.Abstractions.AppError).Assembly.Location)
        ];
    }

    private static string Checksum(string text) {
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    }

    private sealed class InMemoryText(string path, string text) : AdditionalText {
        public override string Path => path;

        public override SourceText GetText(CancellationToken cancellationToken = default) {
            return SourceText.From(text);
        }
    }
}
