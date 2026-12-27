using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Spec 0040 in the generator: unique constraints as declared errors (ELSQL060 to ELSQL062) and the writes that answer
/// them as cases of their result.
/// </summary>
public sealed class SqlWritesGeneratorTests {
    private const string NpgsqlAssemblyAttribute =
        "[assembly: Elarion.Sql.UseElarionSql(Provider = Elarion.Sql.SqlProvider.Npgsql)]";

    private static readonly SchemaSnapshot Snapshot = new() {
        Provider = "postgresql",
        DefaultSchema = "public",
        Tables = [
            new SchemaTable {
                Schema = "public", Name = "clients",
                Columns = [
                    new SchemaColumn { Name = "id", Type = "uuid" },
                    new SchemaColumn { Name = "email", Type = "text" },
                    new SchemaColumn { Name = "name", Type = "text" },
                    new SchemaColumn { Name = "version", Type = "int4" }
                ],
                PrimaryKey = ["id"],
                UniqueKeys = [["email"]],
                UniqueConstraints = [
                    new SchemaUniqueConstraint { Name = "clients_pkey", Columns = ["id"], Primary = true },
                    new SchemaUniqueConstraint { Name = "ux_clients_email", Columns = ["email"] }
                ]
            },
            new SchemaTable {
                Schema = "public", Name = "tags",
                Columns = [new SchemaColumn { Name = "code", Type = "text" }, new SchemaColumn { Name = "label", Type = "text" }],
                PrimaryKey = ["code"],
                UniqueConstraints = [
                    new SchemaUniqueConstraint { Name = "tags_pkey", Columns = ["code"], Primary = true },
                    new SchemaUniqueConstraint { Name = "ux_tags_label", Columns = ["label"] }
                ]
            }
        ]
    };

    private const string Errors =
        """
        [DeclaredError("clients.email_taken", ErrorKind.Conflict)]
        public sealed partial record EmailTaken(string Email);

        [DeclaredError("clients.name_taken", ErrorKind.Conflict)]
        public sealed partial record NameTaken {
            public required string Name { get; init; }
        }
        """;

    private const string Client =
        """
        [SqlRecord("clients")]
        [SqlUnique("ux_clients_email", typeof(EmailTaken))]
        public sealed partial record Client {
            [SqlKey] public required Guid Id { get; init; }
            public required string Email { get; init; }
            public required string Name { get; init; }
            [SqlVersion] public int Version { get; init; }
        }
        """;

    // Spec 0091, FR-009: a conflict call exists only for a record that can make it.
    [Theory]
    [InlineData("[SqlKey] public required string Code { get; init; }", true, true)]
    [InlineData("[SqlKey] public required string Code { get; init; } [SqlVersion] public int Version { get; init; }", true, false)]
    [InlineData("[SqlKey, SqlGenerated] public long Code { get; init; }", false, false)]
    [InlineData("public required string Code { get; init; }", false, false)]
    public void TheConflictCallsOfAnInsertFromAQuery_BuildOnlyWhereTheRecordAllowsThem(string key, bool missing, bool upsert) {
        ErrorsOf("InsertFromAsync").Should().BeEmpty();
        ErrorsOf("InsertFromReturningAsync").Should().BeEmpty();
        ErrorsOf("InsertMissingFromAsync").Should().HaveCount(missing ? 0 : 1);
        ErrorsOf("UpsertFromAsync").Should().HaveCount(upsert ? 0 : 1);

        System.Collections.Generic.IReadOnlyList<Diagnostic> ErrorsOf(string call) {
            return [.. CompileErrors(Record("[SqlRecord(\"labels\")] public sealed partial record Label { " + key
                    + " public required string Text { get; init; } }"),
                "namespace Sample.Domain { using Elarion.Sql; public static class Usage {"
                + " public static object Run(ISqlStatementSession db) => db." + call + "<Label>($\"SELECT 1\"); } }",
                Snapshot with {
                    Tables = [new SchemaTable {
                        Schema = "public", Name = "labels",
                        Columns = [
                            new SchemaColumn { Name = "code", Type = key.Contains("long", StringComparison.Ordinal) ? "int8" : "text" },
                            new SchemaColumn { Name = "text", Type = "text" },
                            .. key.Contains("SqlVersion", StringComparison.Ordinal)
                                ? new[] { new SchemaColumn { Name = "version", Type = "int4" } }
                                : []
                        ],
                        PrimaryKey = ["code"]
                    }]
                })];
        }
    }

    [Fact]
    public void MappedConstraint_TheWholeRowWritesAnswerTheUnionOfTheDeclaredErrors() {
        var errors = CompileErrors(Record(Errors + Client),
            """
            namespace Sample.Domain {
                using Elarion.Abstractions;
                using Elarion.Sql;

                public static class Usage {
                    public static async System.Threading.Tasks.Task Run(ISqlStatementSession db, Client row) {
                        Result<Client, EmailTaken> inserted = await db.InsertAsync(row);
                        Result<Client, EmailTaken> updated = await db.UpdateAsync(row);
                        Result<SqlInsertOrGet<Client>, EmailTaken> got = await db.InsertOrGetAsync(row);
                        bool renamed = await db.UpdateAsync(Client.ByKey(row.Id), Client.Set.Name("n"));
                    }
                }
            }
            """);

        errors.Should().BeEmpty();
    }

    [Fact]
    public void MappedConstraint_BuildsTheErrorFromTheRow_AndListsTheConstraintNames() {
        var result = Generate(Record(Errors + Client + """

            [SqlRecord("tags")]
            [SqlUnique("ux_tags_label", typeof(NameTaken))]
            public sealed partial record Tag {
                [SqlKey] public required string Code { get; init; }
                [SqlColumn("label")] public required string Name { get; init; }
            }
            """));

        result.Diagnostics.Should().BeEmpty();
        Generated(result, "Sample_Domain_Client.SqlRecord.g.cs").Should()
            .Contain("Create(new global::Sample.Domain.EmailTaken(row.Email))");
        Generated(result, "Sample_Domain_Client.SqlMapper.g.cs").Should()
            .Contain("UniqueConstraintNames = [\"ux_clients_email\"]")
            .And.Contain("INSERT INTO clients (id, email, name, version) VALUES (@id, @email, @name, @version) ON CONFLICT (id) DO NOTHING RETURNING id, email, name, version");
        Generated(result, "Sample_Domain_Tag.SqlRecord.g.cs").Should()
            .Contain("Create(new global::Sample.Domain.NameTaken() { Name = row.Name })")
            .And.Contain("UpsertAsync").And.Contain("OverwriteAsync");
    }

    [Theory]
    [InlineData("[SqlUnique(\"ux_clients_email\", typeof(string))]", "is not a declared error")]
    [InlineData("[SqlUnique(\"ux_clients_email\", typeof(EmailTaken))] [SqlUnique(\"ux_clients_email\", typeof(NameTaken))]", "is mapped twice")]
    [InlineData("[SqlUnique(\"clients_pkey\", typeof(EmailTaken))] [SqlUnique(\"ux_clients_email\", typeof(EmailTaken))]", "answers two constraints")]
    [InlineData("[SqlUnique(\" \", typeof(EmailTaken))]", "the constraint name is empty")]
    [InlineData("[SqlUnique(\"ux_clients_email\", typeof(Unbuildable))]", "the parameter 'Code' of its constructor")]
    public void InvalidMapping_IsELSQL060(string attributes, string reason) {
        var result = Generate(Record(Errors + """

            [DeclaredError("clients.unbuildable", ErrorKind.Conflict)]
            public sealed partial record Unbuildable(int Code);

            [SqlRecord("clients")]
            """ + attributes + """

            public sealed partial record Client {
                [SqlKey] public required Guid Id { get; init; }
                public required string Email { get; init; }
                public required string Name { get; init; }
                [SqlVersion] public int Version { get; init; }
            }
            """));

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL060");
        diagnostic.GetMessage().Should().Contain(reason);
    }

    [Fact]
    public void AConstraintTheSnapshotDoesNotHave_IsELSQL061_AndOneOfAnotherTable_ELSQL062() {
        var missing = Generate(Record(Errors + Client.Replace("ux_clients_email", "ux_clients_mail")));
        var elsewhere = Generate(Record(Errors + Client.Replace("ux_clients_email", "ux_tags_label")));

        var warning = missing.Diagnostics.Should().ContainSingle().Which;
        warning.Id.Should().Be("ELSQL061");
        warning.Severity.Should().Be(DiagnosticSeverity.Warning);
        warning.GetMessage().Should().Contain("'ux_clients_mail'").And.Contain("correct the name");
        var error = elsewhere.Diagnostics.Should().ContainSingle().Which;
        error.Id.Should().Be("ELSQL062");
        error.GetMessage().Should().Contain("records for 'public.tags', not for 'public.clients'");
    }

    [Fact]
    public void ASnapshotWithoutConstraintNames_AsksForDbSnapshot() {
        var old = Snapshot with { Tables = [.. Snapshot.Tables.Select(static t => t with { UniqueConstraints = [] })] };

        var result = Generate(Record(Errors + Client), old);

        result.Diagnostics.Should().ContainSingle().Which.GetMessage().Should().Contain("run 'db snapshot' to write them");
    }

    // ---- Binary COPY (FR-008 to FR-010) ------------------------------------------------------------------

    private static readonly SchemaSnapshot CopySnapshot = Snapshot with {
        Tables = [
            .. Snapshot.Tables,
            new SchemaTable {
                Schema = "public", Name = "copies",
                Columns = [
                    new SchemaColumn { Name = "id", Type = "uuid" },
                    new SchemaColumn { Name = "quantity", Type = "int4" },
                    new SchemaColumn { Name = "discount_amount", Type = "numeric" },
                    new SchemaColumn { Name = "discount_currency", Type = "text" },
                    new SchemaColumn { Name = "note", Type = "jsonb", Nullable = true },
                    new SchemaColumn { Name = "created", Type = "timestamptz" }
                ],
                PrimaryKey = ["id"],
                UniqueConstraints = [new SchemaUniqueConstraint { Name = "copies_pkey", Columns = ["id"], Primary = true }]
            }
        ]
    };

    private const string Copy =
        """
        public readonly record struct Money(decimal Amount, string Currency);

        public sealed record Note(string Text);

        [SqlRecord("copies")]
        public sealed partial record CopyRow {
            [SqlKey] public required Guid Id { get; init; }
            // A long the int4 column holds: binary COPY must send it as an int4, which only the snapshot says.
            public long Quantity { get; init; }
            [SqlEmbedded] public Money? Discount { get; init; }
            [SqlJson] public Note? Note { get; init; }
            [SqlGenerated] public DateTimeOffset Created { get; init; }
        }
        """;

    [Fact]
    public void CopyIn_WritesEveryColumnThatIsNotGenerated_WithTheParameterOrTheSnapshotType() {
        var result = Generate(Record(Copy), CopySnapshot);

        result.Diagnostics.Should().BeEmpty();
        var mapper = Generated(result, "Sample_Domain_CopyRow.SqlMapper.g.cs");
        mapper.Should()
            .Contain("CopyIn = \"COPY copies (id, quantity, discount_amount, discount_currency, note) FROM STDIN (FORMAT BINARY)\"")
            .And.Contain("WriteAsync(row.Quantity, \"int4\", cancellationToken)")
            .And.Contain("if (row.Discount is null) await importer.WriteNullAsync(cancellationToken)")
            .And.Contain("WriteAsync(row.Discount.Value.Amount, \"numeric\", cancellationToken)")
            .And.Contain("NpgsqlDbType.Jsonb")
            // Under row-level security the same columns go to the staging table and move with INSERT … SELECT.
            .And.Contain("CopyInStaged = \"COPY \" + global::Elarion.Sql.SqlCopyStaging.Table + \" (id, quantity, discount_amount, discount_currency, note) FROM STDIN (FORMAT BINARY)\"")
            .And.Contain("new(\"copies\", \"id, quantity, discount_amount, discount_currency, note\")");
        mapper.Substring(mapper.IndexOf("CopyRowsAsync(", StringComparison.Ordinal)).Should().NotContain("row.Created");
        Generated(result, "Sample_Domain_CopyRow.SqlRecord.g.cs").Should()
            .Contain("ISqlRecord<CopyRow>.CopyIn => global::Sample.Domain.CopyRowSqlMapper.Copy;");
    }

    [Fact]
    public void CopyIn_CompilesOnTheSession_AndThePortableProviderWritesNoWriter() {
        var errors = CompileErrors(Record(Copy),
            """
            namespace Sample.Domain {
                using Elarion.Sql;

                public static class Usage {
                    public static async System.Threading.Tasks.Task<long> Run(ISqlStatementSession db, CopyRow[] rows) =>
                        await db.CopyInAsync(rows);
                }
            }
            """, CopySnapshot);
        var portable = Driver(CopySnapshot)
            .RunGenerators(CreateCompilation(Record(Copy), null,
                "[assembly: Elarion.Sql.UseElarionSql(Provider = Elarion.Sql.SqlProvider.Portable)]"),
                TestContext.Current.CancellationToken)
            .GetRunResult();

        errors.Should().BeEmpty();
        portable.GeneratedTrees.Select(tree => tree.GetText().ToString()).Should()
            .NotContain(text => text.Contains("CopyIn", StringComparison.Ordinal));
    }

    // ---- Insert many rows over arrays (ADR-0179) -----------------------------------------------------------

    [Fact]
    public void InsertMany_UnnestsOneArrayPerColumnThatIsNotGenerated() {
        var result = Generate(Record(Copy), CopySnapshot);

        result.Diagnostics.Should().BeEmpty();
        var mapper = Generated(result, "Sample_Domain_CopyRow.SqlMapper.g.cs");
        mapper.Should()
            .Contain("InsertManyRows = \"INSERT INTO copies (id, quantity, discount_amount, discount_currency, note) "
                     + "SELECT * FROM unnest(@id, @quantity, @discount_amount, @discount_currency, @note) "
                     + "AS src (id, quantity, discount_amount, discount_currency, note)\"")
            .And.Contain("public InsertManyWriter() : base(InsertManyRows, Insert)")
            .And.Contain("NpgsqlDbType.Array | global::NpgsqlTypes.NpgsqlDbType.Jsonb");
        mapper.Substring(mapper.IndexOf("BindInsertArrays(", StringComparison.Ordinal)).Should().NotContain("row.Created");
        Generated(result, "Sample_Domain_CopyRow.SqlRecord.g.cs").Should()
            .Contain("ISqlRecord<CopyRow>.InsertMany => global::Sample.Domain.CopyRowSqlMapper.InsertMany;");
    }

    [Fact]
    public void InsertMany_AnArrayColumnOrThePortableProvider_WritesNoInsertOverArrays() {
        const string withArray =
            """
            [SqlRecord("copies")]
            public sealed partial record CopyRow {
                [SqlKey] public required Guid Id { get; init; }
                public string[] Tags { get; init; } = [];
            }
            """;
        var arrays = Generate(Record(withArray));
        var portable = Driver(CopySnapshot)
            .RunGenerators(CreateCompilation(Record(Copy), null,
                "[assembly: Elarion.Sql.UseElarionSql(Provider = Elarion.Sql.SqlProvider.Portable)]"),
                TestContext.Current.CancellationToken)
            .GetRunResult();

        arrays.GeneratedTrees.Select(tree => tree.GetText().ToString()).Should()
            .NotContain(text => text.Contains("InsertMany", StringComparison.Ordinal));
        portable.GeneratedTrees.Select(tree => tree.GetText().ToString()).Should()
            .NotContain(text => text.Contains("InsertMany", StringComparison.Ordinal));
    }

    // ---- Upsert many rows (ADR-0289, spec 0140) --------------------------------------------------------------

    [Fact]
    public void UpsertMany_TakesTheConflictClauseOfTheOneRowUpsert_AndTheOrderOfTheKey() {
        var result = Generate(Record(Copy), CopySnapshot);

        result.Diagnostics.Should().BeEmpty();
        Generated(result, "Sample_Domain_CopyRow.SqlMapper.g.cs").Should()
            .Contain("UpsertConflict = \"ON CONFLICT (id) DO UPDATE SET quantity = EXCLUDED.quantity, "
                     + "discount_amount = EXCLUDED.discount_amount, discount_currency = EXCLUDED.discount_currency, "
                     + "note = EXCLUDED.note\"")
            .And.Contain("UpsertManyOrder = \"ORDER BY id\"");
    }

    [Fact]
    public void UpsertMany_CompilesForAListAStreamAndAClause() {
        var errors = CompileErrors(Record(Errors + Client + Copy),
            """
            namespace Sample.Domain {
                using System.Collections.Generic;
                using Elarion.Sql;

                public static class Usage {
                    public static async System.Threading.Tasks.Task Run(ISqlStatementSession db, CopyRow[] rows,
                        IAsyncEnumerable<CopyRow> stream, Client[] clients, System.Threading.CancellationToken ct) {
                        int list = await db.UpsertManyAsync(rows, ct);
                        int streamed = await db.UpsertManyAsync(stream, ct);
                        long copied = await db.CopyInAsync(stream, ct);
                        // A clause is for every record, one with a version included.
                        int clause = await db.UpsertManyAsync(clients, $"ON CONFLICT (email) DO UPDATE SET name = {"n"}", ct);
                    }
                }
            }
            """, CopySnapshot);

        errors.Should().BeEmpty();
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

    private static GeneratorDriverRunResult Generate(string source, SchemaSnapshot? snapshot = null) {
        return Driver(snapshot ?? Snapshot).RunGenerators(CreateCompilation(source, null)).GetRunResult();
    }

    private static IReadOnlyList<Diagnostic> CompileErrors(string source, string usage, SchemaSnapshot? snapshot = null) {
        Driver(snapshot ?? Snapshot).RunGeneratorsAndUpdateCompilation(
            CreateCompilation(source, usage), out var output, out var generatorDiagnostics);
        generatorDiagnostics.Should().BeEmpty();
        return [.. output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
    }

    private static GeneratorDriver Driver(SchemaSnapshot snapshot) {
        return CSharpGeneratorDriver.Create(
            // The contracts generator writes what the declared errors of the source say about themselves, as in an
            // application, so the generated writes compile over them.
            [
                new SqlRecordMapperGenerator().AsSourceGenerator(),
                new Elarion.Abstractions.Generators.DeclaredErrorGenerator().AsSourceGenerator()
            ],
            [new InMemoryText("/app/" + SchemaSnapshot.FileName, snapshot.ToJson())], ParseOptions);
    }

    private static string Generated(GeneratorDriverRunResult result, string fileName) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static CSharpCompilation CreateCompilation(string source, string? usage,
        string providerAttribute = NpgsqlAssemblyAttribute) {
        var trees = new List<SyntaxTree> {
            CSharpSyntaxTree.ParseText(source, ParseOptions), CSharpSyntaxTree.ParseText(providerAttribute, ParseOptions)
        };
        if (usage is not null) trees.Add(CSharpSyntaxTree.ParseText(usage, ParseOptions));

        return CSharpCompilation.Create(
            "SqlWritesGeneratorTests",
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
