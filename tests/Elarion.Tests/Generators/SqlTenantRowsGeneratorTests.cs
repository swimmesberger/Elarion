using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Spec 0042 in the generator: the tenant predicate of every statement a <c>[SqlTenantScoped]</c> record gets, the
/// tenant column left out of its assignments, the record's tenant column, the registered tables, and ELSQL066 to
/// ELSQL068.
/// </summary>
public sealed class SqlTenantRowsGeneratorTests {
    private const string NpgsqlAssemblyAttribute =
        "[assembly: Elarion.Sql.UseElarionSql(Provider = Elarion.Sql.SqlProvider.Npgsql)]";

    private static readonly SchemaSnapshot Snapshot = new() {
        Provider = "postgresql",
        DefaultSchema = "public",
        Tables = [
            new SchemaTable {
                Schema = "public", Name = "projects",
                Columns = [
                    new SchemaColumn { Name = "id", Type = "uuid" },
                    new SchemaColumn { Name = "tenant_id", Type = "uuid" },
                    new SchemaColumn { Name = "name", Type = "text" }
                ],
                PrimaryKey = ["id"],
                UniqueConstraints = [
                    new SchemaUniqueConstraint { Name = "projects_pkey", Columns = ["id"], Primary = true },
                    new SchemaUniqueConstraint { Name = "ux_projects_name", Columns = ["name"] },
                    new SchemaUniqueConstraint { Name = "ux_projects_tenant_name", Columns = ["tenant_id", "name"] }
                ]
            },
            new SchemaTable {
                Schema = "public", Name = "tasks",
                Columns = [
                    new SchemaColumn { Name = "id", Type = "uuid" },
                    new SchemaColumn { Name = "project_id", Type = "uuid" },
                    new SchemaColumn { Name = "tenant_id", Type = "uuid" },
                    new SchemaColumn { Name = "title", Type = "text" },
                    new SchemaColumn { Name = "version", Type = "int4" }
                ],
                PrimaryKey = ["id"]
            },
            new SchemaTable {
                Schema = "public", Name = "labels",
                Columns = [
                    new SchemaColumn { Name = "code", Type = "text" },
                    new SchemaColumn { Name = "workspace", Type = "text" },
                    new SchemaColumn { Name = "text", Type = "text" }
                ],
                PrimaryKey = ["code"]
            },
            new SchemaTable {
                Schema = "public", Name = "users",
                Columns = [new SchemaColumn { Name = "id", Type = "uuid" }, new SchemaColumn { Name = "name", Type = "text" }],
                PrimaryKey = ["id"]
            }
        ]
    };

    private const string Records =
        """
        [SqlRecord("projects")]
        [SqlTenantScoped]
        public sealed partial record Project {
            [SqlKey] public required Guid Id { get; init; }
            public Guid TenantId { get; init; }
            public required string Name { get; init; }
        }

        [SqlRecord("tasks")]
        [SqlTenantScoped]
        public sealed partial record TaskRow {
            [SqlKey] public required Guid Id { get; init; }
            [SqlForeignKey(typeof(Project))] public required Guid ProjectId { get; init; }
            public Guid TenantId { get; init; }
            public required string Title { get; init; }
            [SqlVersion] public int Version { get; init; }
        }

        [SqlRecord("users")]
        public sealed partial record UserRow([property: SqlKey] Guid Id, string Name);
        """;

    [Fact]
    public void EveryStatementByKey_EndsWithTheTenantPredicate() {
        var result = Generate(Record(Records));

        result.Diagnostics.Should().BeEmpty();
        var mapper = Generated(result, "Sample_Domain_Project.SqlMapper.g.cs");
        mapper.Should().Contain("FindByKey = \"SELECT id, tenant_id, name FROM projects WHERE id = @id AND tenant_id = @elarion_tenant\"");
        mapper.Should().Contain("WHERE id = ANY(@id) AND tenant_id = @elarion_tenant ORDER BY id\"");
        mapper.Should().Contain("ExistsByKey = \"SELECT 1 FROM projects WHERE id = @id AND tenant_id = @elarion_tenant\"");
        mapper.Should().Contain("DeleteByKey = \"DELETE FROM projects WHERE id = @id AND tenant_id = @elarion_tenant\"");
        mapper.Should().Contain("DeleteByKeys = \"DELETE FROM projects WHERE id = ANY(@id) AND tenant_id = @elarion_tenant\"");
        mapper.Should().Contain("UpdateByKeysWhere = \" WHERE id = ANY(@id) AND tenant_id = @elarion_tenant\"");
        mapper.Should().Contain("PartialUpdateByKeySuffix = \" WHERE id = @id AND tenant_id = @elarion_tenant\"");
    }

    [Fact]
    public void AWholeRowWrite_NeverAssignsTheTenant_AndReadsTheRowBack() {
        var mapper = Generated(Generate(Record(Records)), "Sample_Domain_Project.SqlMapper.g.cs");

        mapper.Should().Contain(
            "OverwriteByKey = \"UPDATE projects SET name = @name WHERE id = @id AND tenant_id = @elarion_tenant RETURNING id, tenant_id, name\"");
        mapper.Should().Contain(
            "Upsert = \"INSERT INTO projects (id, tenant_id, name) VALUES (@id, @tenant_id, @name) ON CONFLICT (id) DO UPDATE SET name = EXCLUDED.name WHERE projects.tenant_id = EXCLUDED.tenant_id RETURNING id, tenant_id, name\"");
        mapper.Should().Contain(
            "InsertReturning = \"INSERT INTO projects (id, tenant_id, name) VALUES (@id, @tenant_id, @name) RETURNING id, tenant_id, name\"");
        mapper.Should().Contain("new(\"tenant_id\", global::Elarion.Sql.SqlTenantKind.Guid)");
        Generated(Generate(Record(Records)), "Sample_Domain_Project.SqlRecord.g.cs").Should()
            .Contain("global::Elarion.Sql.ISqlRecord<Project>.Tenant => global::Sample.Domain.ProjectSqlMapper.TenantColumn;");
    }

    [Fact]
    public void ManyRowsAndChildren_AreScopedToo() {
        var result = Generate(Record(Records));

        var tasks = Generated(result, "Sample_Domain_TaskRow.SqlMapper.g.cs");
        tasks.Should().Contain(
            "UpdateManyRows = \"UPDATE tasks SET project_id = elarion_v.p1, title = elarion_v.p2, version = version + 1 FROM unnest(@id, @project_id, @title, @version, @tenant_id) AS elarion_v(p0, p1, p2, p3, p4) WHERE id = elarion_v.p0 AND version = elarion_v.p3 AND tenant_id = @elarion_tenant RETURNING");
        Generated(result, "Sample_Domain_TaskRow.SqlForeignKeys.g.cs").Should()
            .Contain("WHERE project_id = ANY(@project_id) AND tenant_id = @elarion_tenant ORDER BY id");
        Generated(result, "Sample_Domain_TaskRow.SqlRecord.g.cs").Should()
            .Contain("ExecuteByKeysAsync<global::Sample.Domain.TaskRow, global::Sample.Domain.TaskRowSqlKey>");
    }

    [Fact]
    public void AVersionedStatement_EndsWithTheTenantPredicate_AndItsBinderFollowsThePlaceholders() {
        // The stamp binds the tenant last, so on PostgreSQL the parameters arrive in placeholder order (ADR-0193).
        var tasks = Generated(Generate(Record(Records)), "Sample_Domain_TaskRow.SqlMapper.g.cs");

        tasks.Should().Contain(
            "UpdateByKeyAndVersion = \"UPDATE tasks SET project_id = @project_id, title = @title, version = version + 1 WHERE id = @id AND version = @version AND tenant_id = @elarion_tenant RETURNING");
        tasks.Should().Contain(
            "DeleteByKeyAndVersion = \"DELETE FROM tasks WHERE id = @id AND version = @version AND tenant_id = @elarion_tenant\"");
        tasks.Should().Contain(
            "PartialUpdateByKeyAndVersionSuffix = \", version = version + 1 WHERE id = @id AND version = @version AND tenant_id = @elarion_tenant RETURNING");

        var update = tasks[tasks.IndexOf("public void BindUpdateParameters", StringComparison.Ordinal)..];
        update = update[..update.IndexOf("    }", StringComparison.Ordinal)];
        string[] order = ["Columns.ProjectId;", "Columns.Title;", "Columns.Id;", "Columns.Version;", "Columns.TenantId;"];
        order.Select(name => update.IndexOf("ParameterName = " + name, StringComparison.Ordinal)).Should()
            .BeInAscendingOrder().And.NotContain(-1);
    }

    [Fact]
    public void TheTenantScopedTables_AreRegistered_AndAnUnscopedRecordIsUnchanged() {
        var result = Generate(Record(Records));

        var tables = Generated(result, "ElarionSqlTenantTables.g.cs");
        tables.Should().Contain("[global::System.Runtime.CompilerServices.ModuleInitializer]");
        tables.Should().Contain("Register(\"projects\", new global::Elarion.Sql.SqlTenantColumn(\"tenant_id\", global::Elarion.Sql.SqlTenantKind.Guid));");
        tables.Should().Contain("Register(\"tasks\",");
        tables.Should().NotContain("users");
        var users = Generated(result, "Sample_Domain_UserRow.SqlMapper.g.cs");
        users.Should().Contain("FindByKey = \"SELECT id, name FROM users WHERE id = @id\"");
        users.Should().NotContain("elarion_tenant").And.NotContain("TenantColumn").And.NotContain("InsertReturning");
    }

    [Fact]
    public void TheGeneratedStatements_Compile() {
        CompileErrors(Record(Records),
            """
            namespace Sample.Domain {
                using Elarion.Sql;

                public static class Usage {
                    public static async System.Threading.Tasks.Task Run(ISqlStatementSession db, Project project, TaskRow task) {
                        await db.InsertAsync(project);
                        await db.CopyInAsync(new[] { project });
                        await db.UpsertAsync(project);
                        await db.InsertOrGetAsync(project);
                        await db.OverwriteAsync(project);
                        await db.FindAsync(Project.ByKey(project.Id));
                        await db.DeleteManyAsync(new[] { Project.ByKey(project.Id) });
                        await db.UpdateManyAsync(new[] { task });
                        _ = db.TenantId<System.Guid>();
                    }
                }
            }
            """).Should().BeEmpty();
    }

    [Fact]
    public void TheTenantRows_AreAReadAndADeleteThatEndWithTheTenantPredicate() {
        var result = Generate(Record(Records));

        result.Diagnostics.Should().BeEmpty();
        var mapper = Generated(result, "Sample_Domain_Project.SqlMapper.g.cs");
        mapper.Should().Contain(
            "SelectTenantRows = \"SELECT id, tenant_id, name FROM projects WHERE tenant_id = @elarion_tenant\";");
        mapper.Should().Contain("DeleteTenantRows = \"DELETE FROM projects WHERE tenant_id = @elarion_tenant\";");
        Generated(result, "Sample_Domain_Project.SqlRecord.g.cs").Should().Contain(
            "public static global::Elarion.Sql.SqlTenantRows<Project> TenantRows { get; } =\n"
            + "        new(global::Sample.Domain.ProjectSqlMapper.SelectTenantRows, global::Sample.Domain.ProjectSqlMapper.DeleteTenantRows);");
        Generated(result, "Sample_Domain_UserRow.SqlRecord.g.cs").Should().NotContain("TenantRows");
        Generated(result, "Sample_Domain_UserRow.SqlMapper.g.cs").Should().NotContain("TenantRows");
    }

    [Fact]
    public void TheTenantRowsOfAQuotedTenantColumn_QuoteIt() {
        var result = Generate(Record(
            """
            [SqlRecord("Projects")]
            [SqlTenantScoped(Column = "TenantId")]
            public sealed partial record Project {
                [SqlColumn("Id")] public required System.Guid Id { get; init; }
                [SqlColumn("TenantId")] public System.Guid TenantId { get; init; }
            }
            """), null);

        Generated(result, "Sample_Domain_Project.SqlMapper.g.cs").Should()
            .Contain("DeleteTenantRows = \"DELETE FROM \\\"Projects\\\" WHERE \\\"TenantId\\\" = @elarion_tenant\";");
    }

    [Fact]
    public void TheTenantRowStatements_CompileBesideTheStatementsByKeys() {
        CompileErrors(Record(Records),
            """
            namespace Sample.Domain {
                using Elarion.Sql;

                public static class Usage {
                    public static async System.Threading.Tasks.Task Run(ISqlStatementSession db, System.Threading.CancellationToken ct) {
                        System.Collections.Generic.List<Project> all = await db.FindManyAsync(Project.TenantRows, ct);
                        all = await db.FindManyAsync(Project.TenantRows, SqlOrderBy.Ascending(Project.SqlColumns.Name), ct);
                        all = await db.FindManyAsync(Project.TenantRows);
                        all = await db.FindManyAsync(new[] { Project.ByKey(System.Guid.Empty) }, ct);
                        int deleted = await db.DeleteManyAsync(Project.TenantRows, ct);
                        deleted = await db.DeleteManyAsync(new[] { Project.ByKey(System.Guid.Empty) }, ct);
                        SqlStatement select = Project.TenantRows.Select(db);
                        await db.InsertManyAsync(all, ct);
                    }
                }
            }
            """).Should().BeEmpty();
    }

    [Fact]
    public void TheTenantPipeline_IsReusedAfterAnIrrelevantEdit() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new SqlRecordMapperGenerator(), Record(Records), "SqlTenantTables", "SqlRecordsChecked");
    }

    [Fact]
    public void AMemberNamedTenantRows_IsELSQL011() {
        var result = Generate(Record(
            """
            [SqlRecord("users")]
            public sealed partial record UserRow([property: SqlKey] Guid Id, string Name) {
                public static int TenantRows => 0;
            }
            """));

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSQL011").Which.GetMessage().Should().Contain("TenantRows");
    }

    [Fact]
    public void TheTenantColumnOfARecordFromTheSchema_IsNotRequired_SoANewRowLeavesItToTheStamp() {
        var source = Record(
            """
            [SqlRecord("projects", FromSchema = true)]
            [SqlTenantScoped]
            public sealed partial record Project;

            [SqlRecord("labels", FromSchema = true)]
            [SqlTenantScoped(Column = "workspace")]
            public sealed partial record Label;
            """);

        var result = Generate(source);

        result.Diagnostics.Should().BeEmpty();
        Generated(result, "Sample_Domain_Project.SqlSchema.g.cs").Should()
            .Contain("public global::System.Guid TenantId { get; init; }")
            .And.NotContain("required global::System.Guid TenantId")
            .And.Contain("public required global::System.Guid Id { get; init; }")
            .And.Contain("public required string Name { get; init; }");
        Generated(result, "Sample_Domain_Label.SqlSchema.g.cs").Should()
            .Contain("public string Workspace { get; init; } = default!;");
        CompileErrors(source,
            """
            namespace Sample.Domain {
                using Elarion.Sql;

                public static class Usage {
                    public static async System.Threading.Tasks.Task Run(ISqlStatementSession db) {
                        await db.InsertAsync(new Project { Id = System.Guid.CreateVersion7(), Name = "a" });
                        await db.InsertAsync(new Label { Code = "a", Text = "a" });
                    }
                }
            }
            """).Should().BeEmpty();
    }

    [Fact]
    public void ADeclaredTenantProperty_StaysAsDeclared() {
        var result = Generate(Record(
            """
            [SqlRecord("projects", FromSchema = true)]
            [SqlTenantScoped]
            public sealed partial record Project {
                public required Guid TenantId { get; init; }
            }
            """));

        result.Diagnostics.Should().BeEmpty();
        Generated(result, "Sample_Domain_Project.SqlSchema.g.cs").Should().NotContain("TenantId");
    }

    [Theory]
    [InlineData("public System.Guid OwnerId { get; init; }", "maps no column 'tenant_id'")]
    [InlineData("public System.Guid? TenantId { get; init; }", "is nullable")]
    [InlineData("public System.DateTime TenantId { get; init; }", "not a Guid, string, int or long")]
    [InlineData("[SqlGenerated] public System.Guid TenantId { get; init; }", "[SqlGenerated]")]
    public void AnInvalidTenantColumn_IsELSQL066(string property, string reason) {
        var result = Generate(Record(
            $$"""
              [SqlRecord("projects")]
              [SqlTenantScoped]
              public sealed partial record Project {
                  [SqlKey] public required System.Guid Id { get; init; }
                  {{property}}
                  public required string Name { get; init; }
              }
              """), null);

        result.Diagnostics.Where(d => d.Id == "ELSQL066").Should().ContainSingle()
            .Which.GetMessage().Should().Contain(reason);
    }

    [Fact]
    public void AnotherColumnName_IsTheTenantColumn() {
        var result = Generate(Record(
            """
            [SqlRecord("projects")]
            [SqlTenantScoped(Column = "workspace")]
            public sealed partial record Project {
                [SqlKey] public required System.Guid Id { get; init; }
                public string Workspace { get; init; } = "";
                public required string Name { get; init; }
            }
            """), null);

        result.Diagnostics.Where(d => d.Id == "ELSQL066").Should().BeEmpty();
        Generated(result, "Sample_Domain_Project.SqlMapper.g.cs").Should()
            .Contain("WHERE id = @id AND workspace = @elarion_tenant\"")
            .And.Contain("new(\"workspace\", global::Elarion.Sql.SqlTenantKind.String)");
    }

    [Fact]
    public void ATenantColumnSpelledInPascalCase_IsQuotedLikeEveryOtherColumn() {
        var result = Generate(Record(
            """
            [SqlRecord("Projects")]
            [SqlTenantScoped(Column = "TenantId")]
            public sealed partial record Project {
                [SqlKey, SqlColumn("Id")] public required System.Guid Id { get; init; }
                [SqlColumn("TenantId")] public System.Guid TenantId { get; init; }
                [SqlColumn("Name")] public required string Name { get; init; }
            }
            """), null);

        result.Diagnostics.Where(d => d.Id == "ELSQL066").Should().BeEmpty();
        var mapper = Generated(result, "Sample_Domain_Project.SqlMapper.g.cs");
        mapper.Should().Contain("WHERE \\\"Id\\\" = @Id AND \\\"TenantId\\\" = @elarion_tenant\"")
            .And.Contain("new(\"\\\"TenantId\\\"\", global::Elarion.Sql.SqlTenantKind.Guid)")
            .And.Contain("DO UPDATE SET \\\"Name\\\" = EXCLUDED.\\\"Name\\\" WHERE \\\"Projects\\\".\\\"TenantId\\\" = EXCLUDED.\\\"TenantId\\\"");
    }

    [Fact]
    public void AUniqueConstraintWithoutTheTenantColumn_IsELSQL067() {
        var result = Generate(Record(
            """
            [DeclaredError("projects.name_taken", ErrorKind.Conflict)]
            public sealed partial record NameTaken(string Name);

            [SqlRecord("projects")]
            [SqlTenantScoped]
            [SqlUnique("ux_projects_name", typeof(NameTaken))]
            [SqlUnique("ux_projects_tenant_name", typeof(NameTakenInTenant))]
            public sealed partial record Project {
                [SqlKey] public required Guid Id { get; init; }
                public Guid TenantId { get; init; }
                public required string Name { get; init; }
            }

            [DeclaredError("projects.name_taken_in_tenant", ErrorKind.Conflict)]
            public sealed partial record NameTakenInTenant(string Name);
            """));

        var warning = result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSQL067").Which;
        warning.Severity.Should().Be(DiagnosticSeverity.Warning);
        warning.GetMessage().Should().Contain("ux_projects_name").And.Contain("'tenant_id'");
    }

    [Fact]
    public void AFixedTextStatementOverTenantRows_WithoutTheTenantColumn_IsELSQL068() {
        var result = Generate(Record(Records + """

            public static class Queries {
                public static System.Threading.Tasks.Task<System.Collections.Generic.List<Project>> Unscoped(ISqlStatementSession db, string name) =>
                    db.QueryAsync<Project>($"SELECT id, tenant_id, name FROM projects WHERE name = {name}");

                public static System.Threading.Tasks.Task<System.Collections.Generic.List<Project>> Scoped(ISqlStatementSession db, string name) =>
                    db.QueryAsync<Project>($"SELECT id, tenant_id, name FROM projects WHERE name = {name} AND tenant_id = {db.TenantId<Guid>()}");

                public static System.Threading.Tasks.Task<int> Users(ISqlStatementSession db, string name) =>
                    db.ExecuteAsync($"DELETE FROM users WHERE name = {name}");

                [System.Diagnostics.CodeAnalysis.SuppressMessage("Elarion.Sql", "ELSQL068", Justification = "every tenant")]
                public static System.Threading.Tasks.Task<int> Purge(ISqlStatementSession db) =>
                    db.ExecuteAsync($"DELETE FROM projects WHERE name = ''");

                public static System.Threading.Tasks.Task<int> Tasks(ISqlStatementSession db) =>
                    db.ExecuteAsync($"DELETE FROM {TaskRow.Table} WHERE title = ''");
            }
            """));

        var warnings = result.Diagnostics.Where(d => d.Id == "ELSQL068").ToList();
        warnings.Should().HaveCount(2);
        warnings.Should().OnlyContain(d => d.Severity == DiagnosticSeverity.Warning);
        warnings.Select(d => d.GetMessage()).Should().Contain(m => m.Contains("'projects'"))
            .And.Contain(m => m.Contains("'tasks'"));
    }

    // Spec 0091: the insert stamps the tenant it writes, but what its query reads is the caller's to filter.
    [Fact]
    public void TheQueryOfAnInsert_OverTenantRows_WithoutTheTenantColumn_IsELSQL068() {
        var result = Generate(Record(Records + """

            public static class Queries {
                public static System.Threading.Tasks.Task<long> Unscoped(ISqlStatementSession db) =>
                    db.InsertFromAsync<Project>($"SELECT id, name FROM projects");

                public static System.Threading.Tasks.Task<long> Scoped(ISqlStatementSession db) =>
                    db.InsertFromAsync<Project>($"SELECT id, name FROM projects WHERE tenant_id = {db.TenantId<Guid>()}");
            }
            """));

        result.Diagnostics.Where(d => d.Id == "ELSQL068").Should().ContainSingle();
    }

    [Fact]
    public void AStatementOfABatchOverTenantRows_WithoutTheTenantColumn_IsELSQL068() {
        var result = Generate(Record(Records + """

            public static partial class Declared {
                [SqlQuery("DELETE FROM tasks WHERE title = @title")]
                public static partial SqlQuery<int> Tasks(string title);

                [SqlQuery("DELETE FROM users WHERE name = @name")]
                public static partial SqlQuery<int> Users(string name);
            }

            public static class Queries {
                public static void Add(ISqlStatementSession db, SqlBatch batch, string name) {
                    batch.Query<Project>($"SELECT id, tenant_id, name FROM projects WHERE name = {name}");
                    batch.Query<Project>($"SELECT id, tenant_id, name FROM projects WHERE tenant_id = {db.TenantId<Guid>()}");
                    batch.Execute($"DELETE FROM users WHERE name = {name}");
                }
            }
            """));

        var messages = result.Diagnostics.Where(d => d.Id == "ELSQL068").Select(d => d.GetMessage()).ToList();
        messages.Should().HaveCount(2).And.Contain(m => m.Contains("'projects'")).And.Contain(m => m.Contains("'tasks'"));
    }

    [Fact]
    public void ADeclaredQueryOverTenantRows_WithoutTheTenantColumn_IsELSQL068_UnlessTheMethodSuppressesIt() {
        var source = Record(Records + """

            public static partial class Queries {
                [SqlQuery("SELECT id, tenant_id, name FROM projects WHERE name = @name")]
                public static partial SqlQuery<System.Collections.Generic.List<Project>> Unscoped(string name);

                [SqlQuery("SELECT id, tenant_id, name FROM projects WHERE name = @name AND tenant_id = @tenant")]
                public static partial SqlQuery<System.Collections.Generic.List<Project>> Scoped(
                    string name, Guid tenant);

                [System.Diagnostics.CodeAnalysis.SuppressMessage("Elarion.Sql", "ELSQL068", Justification = "every tenant")]
                [SqlQuery("DELETE FROM projects WHERE name = @name")]
                public static partial SqlQuery<int> Purge(string name);
            }
            """);
        var result = Generate(source);

        var warning = result.Diagnostics.Where(d => d.Id == "ELSQL068").Should().ContainSingle().Which;
        warning.GetMessage().Should().Contain("'projects'");
        source.Substring(warning.Location.SourceSpan.Start, warning.Location.SourceSpan.Length).Should().Contain("WHERE name = @name\")");
    }

    [Fact]
    public void AnOptionalFilterThatHoldsTheOnlyTenantTest_IsELSQL068_ForTheVariantWithoutIt() {
        var source = Record(Records + """

            public static partial class Queries {
                [SqlQuery("SELECT id, tenant_id, name FROM projects WHERE (@tenant IS NULL OR tenant_id = @tenant)")]
                public static partial SqlQuery<System.Collections.Generic.List<Project>> MaybeScoped(Guid? tenant);

                [SqlQuery("SELECT id, tenant_id, name FROM projects WHERE tenant_id = @tenant AND (@name IS NULL OR name = @name)")]
                public static partial SqlQuery<System.Collections.Generic.List<Project>> Scoped(
                    Guid tenant, string? name);
            }
            """);
        var result = Generate(source);

        var warning = result.Diagnostics.Where(d => d.Id == "ELSQL068").Should().ContainSingle().Which;
        source.Substring(warning.Location.SourceSpan.Start, warning.Location.SourceSpan.Length).Should().Contain("@tenant IS NULL OR");
    }

    private static string Record(string body) {
        return $$"""
                 #nullable enable
                 namespace Sample.Domain {
                     using System;
                     using Elarion.Abstractions;
                     using Elarion.Sql;

                     {{body}}
                 }
                 """;
    }

    private static GeneratorDriverRunResult Generate(string source) {
        return Generate(source, Snapshot);
    }

    private static GeneratorDriverRunResult Generate(string source, SchemaSnapshot? snapshot) {
        return Driver(snapshot).RunGenerators(CreateCompilation(source, null)).GetRunResult();
    }

    private static IReadOnlyList<Diagnostic> CompileErrors(string source, string usage) {
        Driver(Snapshot).RunGeneratorsAndUpdateCompilation(
            CreateCompilation(source, usage), out var output, out var generatorDiagnostics);
        generatorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return [.. output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
    }

    private static GeneratorDriver Driver(SchemaSnapshot? snapshot) {
        return CSharpGeneratorDriver.Create(
            [new SqlRecordMapperGenerator().AsSourceGenerator()],
            snapshot is null ? [] : [new InMemoryText("/app/" + SchemaSnapshot.FileName, snapshot.ToJson())],
            ParseOptions);
    }

    private static string Generated(GeneratorDriverRunResult result, string fileName) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static CSharpCompilation CreateCompilation(string source, string? usage) {
        var trees = new List<SyntaxTree> {
            CSharpSyntaxTree.ParseText(source, ParseOptions),
            CSharpSyntaxTree.ParseText(NpgsqlAssemblyAttribute, ParseOptions)
        };
        if (usage is not null) trees.Add(CSharpSyntaxTree.ParseText(usage, ParseOptions));

        return CSharpCompilation.Create(
            "SqlTenantRowsGeneratorTests",
            trees,
            CreateMetadataReferences(),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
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
            SharedMetadataReferences.FromFile(typeof(Elarion.Abstractions.AppError).Assembly.Location),
            SharedMetadataReferences.FromFile(typeof(Npgsql.NpgsqlParameter).Assembly.Location),
            SharedMetadataReferences.FromFile(typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection)
                .Assembly.Location),
            SharedMetadataReferences.FromFile(
                typeof(Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions)
                    .Assembly.Location)
        ];
    }

    private sealed class InMemoryText(string path, string text) : AdditionalText {
        public override string Path { get; } = path;

        public override SourceText GetText(CancellationToken cancellationToken = default) {
            return SourceText.From(text);
        }
    }
}
