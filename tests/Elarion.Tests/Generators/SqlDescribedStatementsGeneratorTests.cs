using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Described statements in the build (spec 0032): which statements have a text the build knows and are registered for
/// <c>db snapshot</c>, and the check of each against its description in the schema snapshot (ELSQL037 to ELSQL041).
/// The snapshots are written by <see cref="SchemaSnapshot"/> itself, so the generator reads the file <c>db snapshot</c>
/// writes.
/// </summary>
public sealed class SqlDescribedStatementsGeneratorTests {
    private const string ScriptText = "CREATE TABLE devices (device_id text PRIMARY KEY);\n";

    private const string SelectById = "SELECT device_id, name, notes FROM devices WHERE device_id = @p0";

    private static readonly SchemaTable Devices = new() {
        Schema = "public",
        Name = "devices",
        Columns = [
            new SchemaColumn { Name = "device_id", Type = "text" },
            new SchemaColumn { Name = "name", Type = "text" },
            new SchemaColumn { Name = "notes", Type = "text", Nullable = true }
        ],
        PrimaryKey = ["device_id"]
    };

    private static readonly SchemaTable ScopedDevices = new() {
        Schema = "public",
        Name = "scoped_devices",
        Columns = [
            new SchemaColumn { Name = "device_id", Type = "text" },
            new SchemaColumn { Name = "tenant_id", Type = "text" }
        ],
        PrimaryKey = ["device_id"]
    };

    private static readonly SchemaStatement SelectByIdDescribed = new() {
        Text = SelectById,
        Parameters = ["text"],
        Columns = [
            Column("device_id", "text", false),
            Column("name", "text", false),
            Column("notes", "text", true)
        ]
    };

    private const string Records =
        """
        #nullable enable
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Sql;

        namespace Sample.Domain;

        [SqlRecord("devices")]
        public sealed partial record Device {
            [SqlKey] public required string DeviceId { get; init; }
            public required string Name { get; init; }
            public string? Notes { get; init; }
        }

        """;

    [Fact]
    public void AFixedTextStatement_IsRegistered_WithItsParametersNumbered() {
        var catalog = Catalog(Generate(Queries(
            """"
            public static Task<List<Device>> ById(ISqlSession db, string id, CancellationToken ct) =>
                db.QueryAsync<Device>($"{Device.Select} WHERE device_id = {id}", ct);

            public static Task<int> Rename(ISqlSession db, string id, string name, CancellationToken ct) =>
                db.ExecuteAsync($"UPDATE {Device.Table} SET name = {name} WHERE device_id = {id}", ct);

            public static Task<List<Device>> Some(ISqlSession db, string[] ids, int limit, CancellationToken ct) =>
                db.QueryAsync<Device>(
                    $"""
                     {Device.Select}
                     WHERE device_id IN {ids} OR device_id = ANY({SqlArray.Of(ids)})
                     ORDER BY {Device.SqlColumns.Name} {SqlStatement.Verbatim("DESC")}, {Device.SqlColumns.DeviceId.Qualified}
                     LIMIT {limit}
                     """, ct);

            public static Task<long> Count(ISqlSession db, string name, CancellationToken ct) =>
                db.QueryValueAsync<long>($"SELECT count(*) FROM devices " + $"WHERE name = {name}", ct);

            public static Task<string?> NameOf(ISqlSession db, string id, CancellationToken ct) =>
                db.QueryValueOrDefaultAsync<string>($"SELECT name FROM devices WHERE device_id = {id}", ct);

            public static Task<List<string>> Names(ISqlSession db, CancellationToken ct) =>
                db.QueryValuesAsync<string>($"SELECT name FROM devices ORDER BY name", ct);

            public static Task<List<Device>> WithMapper(ISqlSession db, CancellationToken ct) =>
                db.QueryAsync(DeviceSqlMapper.Instance, $"{Device.Select}{SqlStatement.Empty}", ct);
            """"), Snapshot()));

        catalog.Should().Contain(SelectById);
        catalog.Should().Contain("UPDATE devices SET name = @p0 WHERE device_id = @p1");
        catalog.Should().Contain(
            "SELECT device_id, name, notes FROM devices\nWHERE device_id IN (@p0) OR device_id = ANY(@p1)\n"
            + "ORDER BY name DESC, devices.device_id\nLIMIT @p2");
        catalog.Should().Contain("SELECT count(*) FROM devices WHERE name = @p0");
        catalog.Should().Contain("SELECT name FROM devices WHERE device_id = @p0");
        catalog.Should().Contain("SELECT name FROM devices ORDER BY name");
        catalog.Should().Contain("SELECT device_id, name, notes FROM devices");
    }

    // Spec 0103, FR-021: a batch's methods take the statement as the session's do.
    [Fact]
    public void AStatementOfABatch_IsRegistered_AsOnTheSession() {
        var catalog = Catalog(Generate(Queries(
            """
            public static async Task Read(ISqlSession db, string id, string name, CancellationToken ct) {
                var batch = db.CreateBatch();
                batch.Query<Device>($"{Device.Select} WHERE device_id = {id}");
                batch.QueryFirstOrDefault<Device>($"{Device.Select} WHERE name = {name}");
                batch.QuerySingleOrDefault<Device>($"{Device.Select} WHERE notes = {name}");
                batch.QueryValue<long>($"SELECT count(*) FROM devices");
                batch.QueryValueOrDefault<string>($"SELECT name FROM devices WHERE device_id = {id}");
                batch.QueryValues<string>($"SELECT name FROM {Device.Table}");
                batch.Query(DeviceSqlMapper.Instance, $"{Device.Select} WHERE 1 = 1");
                batch.Execute($"UPDATE {Device.Table} SET name = {name} WHERE device_id = {id}");
                await batch.RunAsync(ct);
            }
            """), Snapshot()));

        catalog.Should().BeEquivalentTo(
            SelectById,
            "SELECT device_id, name, notes FROM devices WHERE name = @p0",
            "SELECT device_id, name, notes FROM devices WHERE notes = @p0",
            "SELECT count(*) FROM devices",
            "SELECT name FROM devices WHERE device_id = @p0",
            "SELECT name FROM devices",
            "SELECT device_id, name, notes FROM devices WHERE 1 = 1",
            "UPDATE devices SET name = @p0 WHERE device_id = @p1");
    }

    // Spec 0091: the described text is the insert the call runs, byte for byte, as SqlInsertFromCallTests holds the
    // runtime to it.
    [Fact]
    public void AnInsertFromAQuery_IsRegistered_AsTheInsertItRuns() {
        const string query = "SELECT device_id, name, notes FROM devices WHERE name = ";
        var result = Generate(Queries(
            """
            public static async Task Run(ISqlSession db, string name, CancellationToken ct) {
                await db.InsertFromAsync<Device>($"{Device.Select} WHERE name = {name}", ct);
                await db.InsertMissingFromAsync<Device>($"{Device.Select} WHERE name = {name}", ct);
                await db.UpsertFromAsync<Device>($"{Device.Select} WHERE name = {name}", ct);
                await db.InsertFromReturningAsync<Device>($"{Device.Select} WHERE name = {name}", ct);
                await db.InsertFromAsync<ScopedDevice>($"{Device.Select} WHERE name = {name}", ct);
            }

            public static async Task Read(ISqlSession db, string id, CancellationToken ct) {
                await foreach (var batch in db.QueryBatchesAsync<Device>($"{Device.Select} WHERE device_id = {id}", 100, ct)) { }
            }
            """) + "\n[SqlRecord(\"scoped_devices\")] [SqlTenantScoped] public sealed partial record ScopedDevice {\n"
                 + "    [SqlKey] public required string DeviceId { get; init; }\n    public string TenantId { get; init; } = \"\";\n}\n",
            Snapshot());

        const string insert = "INSERT INTO devices (device_id, name, notes) SELECT src.device_id, src.name, src.notes FROM (\n";
        Catalog(result).Should().BeEquivalentTo(
            insert + query + "@p0" + SqlInsertFromTexts.Suffix,
            insert + query + "@p0" + SqlInsertFromTexts.Suffix + " ON CONFLICT (device_id) DO NOTHING",
            insert + query + "@p0" + SqlInsertFromTexts.Suffix
            + " ON CONFLICT (device_id) DO UPDATE SET name = EXCLUDED.name, notes = EXCLUDED.notes",
            insert + query + "@p0" + SqlInsertFromTexts.Suffix + " RETURNING device_id, name, notes",
            "INSERT INTO scoped_devices (device_id, tenant_id) SELECT src.device_id, @p0 FROM (\n" + query + "@p1"
            + SqlInsertFromTexts.Suffix,
            SelectById);
    }

    [Theory]
    [InlineData("InsertFromAsync")]
    [InlineData("QueryBatchesAsync")]
    public void AnInsertFromAQuery_AndAReadInBatches_TheDatabaseRefuses_AreErrors(string method) {
        var refused = method == "InsertFromAsync"
            ? "INSERT INTO devices (device_id, name, notes) SELECT src.device_id, src.name, src.notes FROM (\nSELECT nope FROM devices"
              + SqlInsertFromTexts.Suffix
            : "SELECT nope FROM devices";
        var result = Generate(Queries(
            "public static object Run(ISqlSession db) => db." + method + "<Device>($\"SELECT nope FROM devices\");"),
            Snapshot([new SchemaStatement { Text = refused, Error = new SchemaStatementError("42703", "column does not exist") }]));

        Ids(result).Should().Contain("ELSQL037");
    }

    [Fact]
    public void ARecordReadInABatch_IsCheckedAgainstTheStatementsResult() {
        var source = Queries(
            """
            public static SqlBatchResult<List<Device>> ById(SqlBatch batch, string id) =>
                batch.Query<Device>($"{Device.Select} WHERE device_id = {id}");
            """);

        Generate(source, Snapshot(statements: [SelectByIdDescribed])).Diagnostics.Should().BeEmpty();
        Ids(Generate(source, Snapshot(statements: []))).Should().Equal("ELSQL041");
        var missing = SelectByIdDescribed with { Columns = [Column("device_id", "text", false), Column("notes", "text", true)] };
        Generate(source, Snapshot(statements: [missing])).Diagnostics.Should().ContainSingle().Which.Id.Should().Be("ELSQL038");
    }

    [Fact]
    public void APagingCall_IsRegistered_AsTheDerivedTableReadItRuns() {
        var catalog = Catalog(Generate(Paging(
            """
            public static Task<OffsetPage<Device>> Offset(ISqlSession db, string id, IOffsetPageRequest request, CancellationToken ct) =>
                db.QueryOffsetPageAsync<Device>($"{Device.Select} WHERE device_id = {id}", request, Sort, cancellationToken: ct);

            public static Task<Page<Device>> Keyset(ISqlSession db, string name, IKeysetPageRequest request, CancellationToken ct) =>
                db.QueryKeysetPageAsync($"{Device.Select} WHERE name = {name}", request, Sort, cancellationToken: ct);

            public static Task<long> Count(ISqlSession db, string name, CancellationToken ct) =>
                db.QueryCountAsync($"SELECT device_id FROM devices WHERE name = {name}", ct);
            """), Snapshot()));

        // The runtime's own constants: a page or a count the session runs starts with exactly this text.
        catalog.Should().BeEquivalentTo(
            SqlPagingExtensions.PagePrefix + SelectById + SqlPagingExtensions.PageSuffix,
            SqlPagingExtensions.PagePrefix + "SELECT device_id, name, notes FROM devices WHERE name = @p0" + SqlPagingExtensions.PageSuffix,
            SqlPagingExtensions.CountPrefix + "SELECT device_id FROM devices WHERE name = @p0" + SqlPagingExtensions.CountSuffix);
        catalog[0].Should().StartWith("SELECT * FROM (\n").And.EndWith("\n) AS elarion_page");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APageRead_IsCheckedAgainstItsRecord_NamedOrInferredFromTheSortMap(bool named) {
        var call = named ? "db.QueryOffsetPageAsync<Device>" : "db.QueryOffsetPageAsync";
        var source = Paging(
            $$"""
              public static Task<OffsetPage<Device>> Offset(ISqlSession db, string id, IOffsetPageRequest request, CancellationToken ct) =>
                  {{call}}($"{Device.Select} WHERE device_id = {id}", request, Sort, cancellationToken: ct);
              """);
        var text = SqlPagingExtensions.PagePrefix + SelectById + SqlPagingExtensions.PageSuffix;

        Generate(source, Snapshot(statements: [SelectByIdDescribed with { Text = text }])).Diagnostics.Should().BeEmpty();

        var missing = SelectByIdDescribed with { Text = text, Columns = [Column("device_id", "text", false), Column("notes", "text", true)] };
        var diagnostic = Generate(source, Snapshot(statements: [missing])).Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL038");
        diagnostic.GetMessage().Should().Contain("'name'");

        Ids(Generate(source, Snapshot(statements: [SelectByIdDescribed]))).Should().Equal("ELSQL041");
    }

    [Fact]
    public void ACount_IsCheckedForRefusal_ButNotAgainstARecord() {
        var source = Paging(
            """
            public static Task<long> Count(ISqlSession db, string id, CancellationToken ct) =>
                db.QueryCountAsync($"{Device.Select} WHERE colour = {id}", ct);
            """);
        var text = SqlPagingExtensions.CountPrefix + "SELECT device_id, name, notes FROM devices WHERE colour = @p0"
                                                   + SqlPagingExtensions.CountSuffix;

        Generate(source, Snapshot(statements: [new SchemaStatement { Text = text, Columns = [new SchemaStatementColumn { Name = "count", Type = "int8" }] }]))
            .Diagnostics.Should().BeEmpty();
        Ids(Generate(source, Snapshot(statements: [new SchemaStatement { Text = text, Error = new SchemaStatementError("42703", "no colour") }])))
            .Should().Equal("ELSQL037");
    }

    [Fact]
    public void APagingCall_WithAStatementComposedAtRunTime_IsNotRegistered() {
        var result = Generate(Paging(
            """
            public static Task<OffsetPage<Device>> Offset(ISqlSession db, SqlStatement sql, IOffsetPageRequest request, CancellationToken ct) =>
                db.QueryOffsetPageAsync(sql, request, Sort, cancellationToken: ct);

            public static Task<Page<Device>> Keyset(ISqlSession db, string? name, IKeysetPageRequest request, CancellationToken ct) {
                var where = new SqlWhere();
                if (name is not null) where.And($"name = {name}");
                return db.QueryKeysetPageAsync($"{Device.Select} {where}", request, Sort, cancellationToken: ct);
            }
            """), Snapshot(statements: []));

        result.Diagnostics.Should().BeEmpty();
        result.GeneratedTrees.Should().NotContain(tree => tree.FilePath.EndsWith("ElarionSqlStatements.g.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void AStatementComposedAtRunTime_IsNotRegistered() {
        var result = Generate(Queries(
            """
            public static Task<List<Device>> Filtered(ISqlSession db, string? name, SqlOrderBy orderBy, CancellationToken ct) {
                var where = new SqlWhere();
                if (name is not null) where.And($"name = {name}");
                return db.QueryAsync<Device>($"{Device.Select} {where} {orderBy}", ct);
            }

            public static Task<List<Device>> Fragment(ISqlSession db, SqlStatement predicate, object value, CancellationToken ct) {
                var statement = new SqlStatement($"{Device.Select} WHERE name = {value}");
                return db.QueryAsync<Device>($"{Device.Select} WHERE {predicate}", ct);
            }

            public static Task<List<Device>> Boxed(ISqlSession db, object value, CancellationToken ct) =>
                db.QueryAsync<Device>($"{Device.Select} WHERE name = {value}", ct);
            """), Snapshot());

        result.GeneratedTrees.Should().NotContain(tree => tree.FilePath.EndsWith("ElarionSqlStatements.g.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void WithoutAPostgreSqlSnapshot_NoStatementIsRegistered() {
        var source = Queries(
            """
            public static Task<List<Device>> ById(ISqlSession db, string id, CancellationToken ct) =>
                db.QueryAsync<Device>($"{Device.Select} WHERE device_id = {id}", ct);
            """);

        Generate(source, null).GeneratedTrees.Should().NotContain(tree => tree.FilePath.EndsWith("ElarionSqlStatements.g.cs", StringComparison.Ordinal));
        Generate(source, Snapshot() with { Provider = "sqlite", DefaultSchema = null, Tables = [Devices with { Schema = null }] })
            .GeneratedTrees.Should().NotContain(tree => tree.FilePath.EndsWith("ElarionSqlStatements.g.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void AStatementTheSnapshotDoesNotDescribe_IsAWarning_AndASnapshotThatDescribesNoneChecksNothing() {
        var source = Queries(
            """
            public static Task<List<Device>> ById(ISqlSession db, string id, CancellationToken ct) =>
                db.QueryAsync<Device>($"{Device.Select} WHERE device_id = {id}", ct);
            """);

        var diagnostic = Generate(source, Snapshot(statements: [])).Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL041");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().BeGreaterThan(0);

        Generate(source, Snapshot(statements: null)).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void AStatementTheDatabaseRefuses_IsAnError() {
        var source = Queries(
            """
            public static Task<List<Device>> ById(ISqlSession db, string id, CancellationToken ct) =>
                db.QueryAsync<Device>($"{Device.Select} WHERE colour = {id}", ct);
            """);
        var refused = new SchemaStatement {
            Text = "SELECT device_id, name, notes FROM devices WHERE colour = @p0",
            Error = new SchemaStatementError("42703", "column \"colour\" does not exist")
        };

        var diagnostic = Generate(source, Snapshot(statements: [refused])).Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL037");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.GetMessage().Should().Contain("42703").And.Contain("column \"colour\" does not exist");
    }

    [Fact]
    public void ARecordReadByADescribedStatement_MatchingItsResult_HasNoDiagnostic() {
        var source = Queries(
            """
            public static Task<List<Device>> ById(ISqlSession db, string id, CancellationToken ct) =>
                db.QueryAsync<Device>($"{Device.Select} WHERE device_id = {id}", ct);
            """);

        Generate(source, Snapshot(statements: [SelectByIdDescribed])).Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("SELECT device_id, notes FROM devices", "ELSQL038", "'name'")]
    [InlineData("SELECT device_id, length(name) AS name, notes FROM devices", "ELSQL039", "'int4'")]
    [InlineData("SELECT device_id, notes AS name, notes FROM devices", "ELSQL040", "public.devices.notes")]
    [InlineData("SELECT device_id, coalesce(notes, '') AS name, notes FROM devices", null, null)]
    public void ARecordReadByADescribedStatement_IsCheckedAgainstItsResult(string text, string? expected, string? named) {
        var source = Queries(
            $$""""
              public static Task<Device?> First(ISqlSession db, CancellationToken ct) =>
                  db.QueryFirstOrDefaultAsync<Device>($"""{{text}}""", ct);
              """");
        var columns = text switch {
            "SELECT device_id, notes FROM devices" => new[] { Column("device_id", "text", false), Column("notes", "text", true) },
            "SELECT device_id, length(name) AS name, notes FROM devices" =>
                [Column("device_id", "text", false), new SchemaStatementColumn { Name = "name", Type = "int4" }, Column("notes", "text", true)],
            "SELECT device_id, notes AS name, notes FROM devices" =>
                [Column("device_id", "text", false), Column("notes", "text", true) with { Name = "name" }, Column("notes", "text", true)],
            _ => [Column("device_id", "text", false), new SchemaStatementColumn { Name = "name", Type = "text" }, Column("notes", "text", true)]
        };

        var result = Generate(source, Snapshot(statements: [new SchemaStatement { Text = text, Columns = columns }]));

        if (expected is null) {
            result.Diagnostics.Should().BeEmpty();
            return;
        }

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be(expected);
        diagnostic.GetMessage().Should().Contain("Sample.Domain.Device").And.Contain(named!);
    }

    [Theory]
    [InlineData("Remark?", null)]
    [InlineData("Remark", "ELSQL040")]
    public void AColumnOfANullableValueObject_MayReadAResultColumnThatAllowsNull(string type, string? expected) {
        // Regression: a nullable value object reads as null when all of its columns are NULL, so a member that is not
        // nullable itself may read a result column that allows NULL.
        var source = Records +
                     $$""""
                       public readonly record struct Remark(string Notes);

                       [SqlRecord("devices")]
                       public sealed partial record DeviceRemark {
                           [SqlKey] public required string DeviceId { get; init; }
                           [SqlEmbedded(Prefix = "")] public {{type}} Remark { get; init; }
                       }

                       public static class Queries {
                           public static Task<List<DeviceRemark>> All(ISqlSession db, CancellationToken ct) =>
                               db.QueryAsync<DeviceRemark>($"""SELECT device_id, notes FROM devices""", ct);
                       }
                       """";
        var described = new SchemaStatement {
            Text = "SELECT device_id, notes FROM devices",
            Columns = [Column("device_id", "text", false), Column("notes", "text", true)]
        };

        var ids = Ids(Generate(source, Snapshot(statements: [described])));

        // The non-nullable value object is also reported against its table (ELSQL024).
        ids.Should().Equal(expected is null ? [] : ["ELSQL024", expected]);
    }

    [Fact]
    public void AWriteAndAReadByTheCallersMapper_AreCheckedForRefusal_ButNotAgainstARecord() {
        var source = Queries(
            """
            public static Task<int> Touch(ISqlSession db, CancellationToken ct) =>
                db.ExecuteAsync($"SELECT 1 AS other", ct);

            public static Task<List<Device>> WithMapper(ISqlSession db, CancellationToken ct) =>
                db.QueryAsync(DeviceSqlMapper.Instance, $"SELECT 1 AS other", ct);
            """);
        var described = new SchemaStatement { Text = "SELECT 1 AS other", Columns = [new SchemaStatementColumn { Name = "other", Type = "int4" }] };

        Generate(source, Snapshot(statements: [described])).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void AStaleSnapshot_ChecksNoStatement() {
        var source = Queries(
            """
            public static Task<List<Device>> ById(ISqlSession db, string id, CancellationToken ct) =>
                db.QueryAsync<Device>($"{Device.Select} WHERE device_id = {id}", ct);
            """);

        Ids(Generate(source, Snapshot(statements: []), [("V1__create_devices.sql", ScriptText), ("V2__more.sql", "SELECT 1;\n")]))
            .Should().Equal("ELSQL027");
    }

    [Fact]
    public void ColumnTokens_AreGenerated_AndComposeWithSqlOrderByAndSqlWhere() {
        var source = Queries(
            """
            public static Task<List<Device>> Sorted(ISqlSession db, string? sort, string? name, CancellationToken ct) {
                var orderBy = sort switch {
                    "name" => SqlOrderBy.Ascending(Device.SqlColumns.Name),
                    "-name" => SqlOrderBy.Descending(Device.SqlColumns.Name),
                    _ => SqlOrderBy.By(Device.SqlColumns.DeviceId, descending: false)
                };
                var where = new SqlWhere();
                if (name is not null) where.And($"{Device.SqlColumns.Name} = {name}");
                return db.QueryAsync<Device>($"{Device.Select} {where} {orderBy.ThenAscending(Device.SqlColumns.DeviceId)}", ct);
            }
            """);

        var compiled = Compile(source, Snapshot());
        compiled.Errors.Should().BeEmpty();
        compiled.Generated.Should().Contain(
            "public static global::Elarion.Sql.SqlColumn<Device> Name { get; } =\n            new(\"devices\", \"name\");");
    }

    [Fact]
    public void AMemberNamedSqlColumns_CollidesWithTheGeneratedTokens() {
        var result = Generate(Records +
                              """
                              [SqlRecord("other")]
                              public sealed partial record Other {
                                  public int Id { get; init; }
                                  public string SqlColumns { get; init; } = "";
                              }
                              """, null);

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSQL011").Which.GetMessage().Should().Contain("SqlColumns");
    }

    [Fact]
    public void TheStatementPipeline_IsReusedAfterAnIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new SqlRecordMapperGenerator(),
            Queries(
                """
                public static Task<List<Device>> ById(ISqlSession db, string id, CancellationToken ct) =>
                    db.QueryAsync<Device>($"{Device.Select} WHERE device_id = {id}", ct);
                """),
            "SqlStatementSites", "SqlStatementsChecked");
    }

    private static SchemaStatementColumn Column(string name, string type, bool nullable) {
        return new SchemaStatementColumn { Name = name, Type = type, Nullable = nullable, Table = "public.devices", Column = name };
    }

    private static string Queries(string members) {
        return Records + "public static class Queries {\n" + members + "\n}\n";
    }

    // The sort map's type binds before the generator runs, though the SortBy column it names does not.
    private static string Paging(string members) {
        return "using Elarion.Abstractions.Paging;\n" + Records + "public static class Queries {\n"
               + "private static readonly SqlSortMap<Device> Sort = SqlSortMap<Device>.CreateBuilder(\"id\", Device.SortBy.DeviceId).Build();\n"
               + members + "\n}\n";
    }

    private static SchemaSnapshot Snapshot(IReadOnlyList<SchemaStatement>? statements = null) {
        return new SchemaSnapshot {
            Provider = "postgresql",
            DefaultSchema = "public",
            Streams = [
                new SchemaSnapshotStream {
                    HistoryTable = "elarion_schema_history",
                    Steps = [new SchemaSnapshotStep("sql", "1", "V1__create_devices.sql", Checksum(ScriptText))]
                }
            ],
            Tables = [Devices, ScopedDevices],
            Statements = statements
        };
    }

    private static IReadOnlyList<string> Catalog(GeneratorDriverRunResult result) {
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var catalog = result.GeneratedTrees
            .Single(tree => tree.FilePath.EndsWith("ElarionSqlStatements.g.cs", StringComparison.Ordinal))
            .GetRoot();
        return [
            .. catalog.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax>()
                .Where(literal => literal.IsKind(SyntaxKind.StringLiteralExpression))
                .Select(literal => literal.Token.ValueText)
        ];
    }

    private static IReadOnlyList<string> Ids(GeneratorDriverRunResult result) {
        return [.. result.Diagnostics.Select(d => d.Id)];
    }

    private static GeneratorDriverRunResult Generate(string source, SchemaSnapshot? snapshot,
        IReadOnlyList<(string Name, string Text)>? scripts = null) {
        return Driver(snapshot, scripts).RunGenerators(CreateCompilation(source)).GetRunResult();
    }

    private static (IReadOnlyList<Diagnostic> Errors, string Generated) Compile(string source, SchemaSnapshot? snapshot) {
        var driver = Driver(snapshot, null).RunGeneratorsAndUpdateCompilation(CreateCompilation(source), out var output, out var generatorDiagnostics);
        generatorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var generated = string.Join("\n", driver.GetRunResult().GeneratedTrees.Select(tree => tree.GetText().ToString()));
        return ([.. output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)], generated.Replace("\r\n", "\n"));
    }

    private static GeneratorDriver Driver(SchemaSnapshot? snapshot, IReadOnlyList<(string Name, string Text)>? scripts) {
        var files = new List<AdditionalText>();
        if (snapshot is not null) files.Add(new InMemoryText("/app/" + SchemaSnapshot.FileName, snapshot.ToJson()));
        foreach (var (name, content) in scripts ?? [("V1__create_devices.sql", ScriptText)])
            files.Add(new InMemoryText("/app/Migrations/" + name, content));

        return CSharpGeneratorDriver.Create([new SqlRecordMapperGenerator().AsSourceGenerator()], files, ParseOptions);
    }

    private static CSharpCompilation CreateCompilation(string source) {
        return CSharpCompilation.Create(
            "SqlDescribedStatementsGeneratorTests",
            [CSharpSyntaxTree.ParseText(source, ParseOptions)],
            CreateMetadataReferences(),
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
