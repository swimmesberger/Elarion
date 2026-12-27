using AwesomeAssertions;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// The key statements the SQL record generator emits for a record with <c>[SqlKey]</c> (spec 0010, ADR-0137): the
/// statement texts, the key type and its factory, the assignments, the diagnostics, and which calls do not build.
/// </summary>
public sealed class SqlKeyStatementsGeneratorTests {
    private const string NpgsqlAssemblyAttribute =
        "[assembly: Elarion.Sql.UseElarionSql(Provider = Elarion.Sql.SqlProvider.Npgsql)]";

    private const string Records =
        """
        #nullable enable
        namespace Sample.Domain {
            using Elarion.Sql;

            public enum OrderStatus { Draft = 0, Shipped = 1 }

            [SqlRecord("orders")]
            public sealed partial record Order {
                [SqlKey] public required System.Guid Id { get; init; }
                public required OrderStatus Status { get; init; }
                public System.DateTimeOffset? ShippedAt { get; init; }
                public string? Note { get; init; }
                [SqlVersion] public int Version { get; init; }
            }

            [SqlRecord("order_lines")]
            public sealed partial record OrderLine {
                [SqlKey] public required System.Guid OrderId { get; init; }
                [SqlKey] public required int Line { get; init; }
                public required string Sku { get; init; }
            }

            [SqlRecord("countries")]
            public sealed partial record Country {
                [SqlKey] public required string Code { get; init; }
                public required string Name { get; init; }
            }

            [SqlRecord("events")]
            public sealed partial record Event {
                [SqlKey, SqlGenerated] public long Id { get; init; }
                public required string Name { get; init; }
                [SqlGenerated] public System.DateTimeOffset CreatedAt { get; init; }
            }

            [SqlRecord("widgets")]
            public sealed partial record Widget {
                public required System.Guid Id { get; init; }
                public required string Name { get; init; }
            }
        }
        """;

    private const string XminRecord =
        """
        #nullable enable
        namespace Sample.Domain {
            using Elarion.Sql;

            [SqlRecord("documents")]
            public sealed partial record Document {
                [SqlKey] public required System.Guid Id { get; init; }
                public required string Title { get; init; }
                [SqlColumn("xmin"), SqlVersion, SqlGenerated] public uint Version { get; init; }
            }
        }
        """;

    [Fact]
    public void VersionedRecord_EmitsTheKeyStatementsWithTheVersionPredicate() {
        var result = Generate(Records);

        NoErrors(result);
        var mapper = GetGenerated(result, "Sample_Domain_Order.SqlMapper.g.cs");
        mapper.Should().Contain(
            "public const string FindByKey = \"SELECT id, status, shipped_at, note, version FROM orders WHERE id = @id\";");
        mapper.Should().Contain("public const string ExistsByKey = \"SELECT 1 FROM orders WHERE id = @id\";");
        mapper.Should().Contain("public const string DeleteByKey = \"DELETE FROM orders WHERE id = @id\";");
        mapper.Should().Contain(
            "public const string DeleteByKeyAndVersion = \"DELETE FROM orders WHERE id = @id AND version = @version\";");
        mapper.Should().Contain(
            "public const string UpdateByKeyAndVersion = \"UPDATE orders SET status = @status, shipped_at = @shipped_at, note = @note, version = version + 1 WHERE id = @id AND version = @version RETURNING id, status, shipped_at, note, version\";");
        mapper.Should().Contain("public const string PartialUpdatePrefix = \"UPDATE orders SET \";");
        mapper.Should().Contain(
            "public const string PartialUpdateByKeySuffix = \", version = version + 1 WHERE id = @id\";");
        mapper.Should().Contain(
            "public const string PartialUpdateByKeyAndVersionSuffix = \", version = version + 1 WHERE id = @id AND version = @version RETURNING id, status, shipped_at, note, version\";");
        // A versioned record has no unchecked whole-row write.
        mapper.Should().NotContain("OverwriteByKey");
        mapper.Should().NotContain("Upsert");
        mapper.Should().Contain("public readonly record struct OrderSqlKey(global::System.Guid Id);");

        var record = GetGenerated(result, "Sample_Domain_Order.SqlRecord.g.cs");
        record.Should().Contain(
            "partial record Order : global::Elarion.Sql.ISqlVersionedRecord<Order, global::Sample.Domain.OrderSqlKey, int>");
        record.Should().Contain("public static global::Sample.Domain.OrderSqlKey ByKey(global::System.Guid id) => new(id);");
        record.Should().Contain(
            "public static global::Elarion.Sql.SqlAssignment<Order> Status(global::Sample.Domain.OrderStatus value) =>");
        // An enum is assigned by name, as its column stores it (spec 0017).
        record.Should().Contain("new(0, global::Elarion.Sql.Generated.SqlKeyStatementsGeneratorTestsSqlValues.ToText(value));");
        record.Should().Contain(
            "public static global::Elarion.Sql.SqlAssignment<Order> ShippedAt(global::System.DateTimeOffset? value) =>");
        record.Should().Contain("public static global::Elarion.Sql.SqlAssignment<Order> Note(string? value) =>");
        // No assignment for the key or the version.
        record.Should().NotContain("SqlAssignment<Order> Id(");
        record.Should().NotContain("SqlAssignment<Order> Version(");
        record.Should().Contain("public static class OrderSqlKeyStatements");
        record.Should().NotContain("OverwriteAsync");
        record.Should().NotContain("UpsertAsync");
    }

    [Fact]
    public void CompositeKey_TakesItsPropertiesInDeclarationOrder() {
        var result = Generate(Records);

        NoErrors(result);
        var mapper = GetGenerated(result, "Sample_Domain_OrderLine.SqlMapper.g.cs");
        mapper.Should().Contain(
            "public const string FindByKey = \"SELECT order_id, line, sku FROM order_lines WHERE order_id = @order_id AND line = @line\";");
        mapper.Should().Contain(
            "public const string Upsert = \"INSERT INTO order_lines (order_id, line, sku) VALUES (@order_id, @line, @sku) ON CONFLICT (order_id, line) DO UPDATE SET sku = EXCLUDED.sku\";");
        mapper.Should().Contain("public readonly record struct OrderLineSqlKey(global::System.Guid OrderId, int Line);");

        var record = GetGenerated(result, "Sample_Domain_OrderLine.SqlRecord.g.cs");
        record.Should().Contain(
            "public static global::Sample.Domain.OrderLineSqlKey ByKey(global::System.Guid orderId, int line) => new(orderId, line);");
    }

    [Fact]
    public void UnversionedRecord_HasOverwriteAndUpsertAndNoCheckedUpdate() {
        var result = Generate(Records);

        NoErrors(result);
        var mapper = GetGenerated(result, "Sample_Domain_Country.SqlMapper.g.cs");
        mapper.Should().Contain(
            "public const string OverwriteByKey = \"UPDATE countries SET name = @name WHERE code = @code\";");
        mapper.Should().Contain(
            "public const string Upsert = \"INSERT INTO countries (code, name) VALUES (@code, @name) ON CONFLICT (code) DO UPDATE SET name = EXCLUDED.name\";");
        mapper.Should().Contain("public const string PartialUpdateByKeySuffix = \" WHERE code = @code\";");
        mapper.Should().NotContain("UpdateByKeyAndVersion");

        var record = GetGenerated(result, "Sample_Domain_Country.SqlRecord.g.cs");
        record.Should().Contain(
            "partial record Country : global::Elarion.Sql.ISqlKeyedRecord<Country, global::Sample.Domain.CountrySqlKey>");
        record.Should().Contain("OverwriteAsync(this global::Elarion.Sql.ISqlStatementSession session, global::Sample.Domain.Country row");
        record.Should().Contain("UpsertAsync(this global::Elarion.Sql.ISqlStatementSession session, global::Sample.Domain.Country row");
    }

    [Fact]
    public void GeneratedColumns_AreNotSentAndAreReadBack() {
        var result = Generate(Records);

        NoErrors(result);
        var mapper = GetGenerated(result, "Sample_Domain_Event.SqlMapper.g.cs");
        mapper.Should().Contain("public const string Insert = \"INSERT INTO events (name) VALUES (@name)\";");
        mapper.Should().Contain(
            "public const string InsertReturning = \"INSERT INTO events (name) VALUES (@name) RETURNING id, name, created_at\";");
        mapper.Should().Contain(
            "public const string OverwriteByKey = \"UPDATE events SET name = @name WHERE id = @id RETURNING id, name, created_at\";");
        // A key the database assigns cannot be upserted.
        mapper.Should().NotContain("Upsert");

        var insertBinder = Between(mapper, "public void BindInsertParameters(", "    }");
        insertBinder.Should().Contain("Columns.Name;");
        insertBinder.Should().NotContain("Columns.Id;");
        insertBinder.Should().NotContain("Columns.CreatedAt;");

        // The update binds the generated key for its predicate, never the other generated column.
        var updateBinder = Between(mapper, "public void BindUpdateParameters(", "    }");
        updateBinder.Should().Contain("Columns.Id;");
        updateBinder.Should().Contain("Columns.Name;");
        updateBinder.Should().NotContain("Columns.CreatedAt;");

        var record = GetGenerated(result, "Sample_Domain_Event.SqlRecord.g.cs");
        record.Should().Contain("InsertReturningCommandText => global::Sample.Domain.EventSqlMapper.InsertReturning;");
        record.Should().NotContain("UpsertAsync");
        record.Should().NotContain("SqlAssignment<Event> CreatedAt(");
    }

    [Fact]
    public void RecordWithoutGeneratedColumns_InsertsWithoutReadingBack() {
        var result = Generate(Records);

        NoErrors(result);
        GetGenerated(result, "Sample_Domain_Widget.SqlMapper.g.cs").Should().NotContain("InsertReturning =");
        GetGenerated(result, "Sample_Domain_Widget.SqlRecord.g.cs")
            .Should().Contain("InsertReturningCommandText => null;");
    }

    [Fact]
    public void XminVersion_IsComparedAndReadBackAndBindsAsXid() {
        var result = Generate(XminRecord, NpgsqlAssemblyAttribute);

        NoErrors(result);
        var mapper = GetGenerated(result, "Sample_Domain_Document.SqlMapper.g.cs");
        mapper.Should().Contain(
            "public const string UpdateByKeyAndVersion = \"UPDATE documents SET title = @title WHERE id = @id AND xmin = @xmin RETURNING id, title, xmin\";");
        mapper.Should().Contain("public const string Insert = \"INSERT INTO documents (id, title) VALUES (@id, @title)\";");
        mapper.Should().Contain("public const string PartialUpdateByKeySuffix = \" WHERE id = @id\";");
        mapper.Should().Contain("Version = reader.GetFieldValue<uint>(ordinals.Version)");
        // Applied only to an Npgsql parameter, so the assembly still runs on another provider.
        mapper.Should().MatchRegex(
            @"if \(parameter is global::Npgsql\.NpgsqlParameter (npgsql\d+)\) \1\.NpgsqlDbType = global::NpgsqlTypes\.NpgsqlDbType\.Xid;");

        GetGenerated(result, "Sample_Domain_Document.SqlRecord.g.cs").Should().Contain(
            "global::Elarion.Sql.ISqlVersionedRecord<Document, global::Sample.Domain.DocumentSqlKey, uint>");
    }

    [Fact]
    public void GeneratedSource_CompilesAndEveryStatementCanBeCalled() {
        const string usage =
            """
            #nullable enable
            namespace Sample.App {
                using Elarion.Sql;
                using Sample.Domain;

                public static class Calls {
                    public static async System.Threading.Tasks.Task Run(ISqlSession sql, System.Guid id, System.Threading.CancellationToken ct) {
                        Order? found = await sql.FindAsync(Order.ByKey(id), ct);
                        Elarion.Abstractions.Result<Order> checkedFind = await sql.FindAsync(Order.ByKey(id), 3, ct);
                        bool deleted = await sql.DeleteAsync(Order.ByKey(id), ct);
                        Elarion.Abstractions.Result<Order> updated = await sql.UpdateAsync(found!, ct);
                        Elarion.Abstractions.Result<Order> partialByRow = await sql.UpdateAsync(found!, Order.Set.Status(OrderStatus.Shipped));
                        Elarion.Abstractions.Result deletedRow = await sql.DeleteAsync(found!, ct);
                        bool existed = await sql.UpdateAsync(Order.ByKey(id), Order.Set.Status(OrderStatus.Shipped), Order.Set.ShippedAt(null));
                        bool existedWithToken = await sql.UpdateAsync(Order.ByKey(id), [Order.Set.Note("n")], ct);
                        OrderLine? line = await sql.FindAsync(OrderLine.ByKey(id, 1), ct);
                        Country country = await sql.UpsertAsync(new Country { Code = "AT", Name = "Austria" }, ct);
                        Elarion.Abstractions.Result<Country> overwritten = await sql.OverwriteAsync(country, ct);
                        Event inserted = await sql.InsertAsync(new Event { Name = "e" }, ct);
                        Elarion.Abstractions.Result<Event> overwrittenEvent = await sql.OverwriteAsync(inserted, ct);
                        Widget widget = await sql.InsertAsync(new Widget { Id = id, Name = "w" }, ct);
                        Order? held = await sql.FindAsync(Order.ByKey(id), Elarion.Abstractions.Coordination.RowLockMode.NoKeyUpdate, ct);
                        Elarion.Abstractions.Result<Order> heldAtVersion = await sql.FindAsync(Order.ByKey(id), 3, Elarion.Abstractions.Coordination.RowLockMode.Update, ct);
                        Country? heldCountry = await sql.FindAsync(Country.ByKey("AT"), Elarion.Abstractions.Coordination.RowLockMode.Share);
                    }
                }
            }
            """;

        CompileErrors(Records, usage).Should().BeEmpty();
        CompileErrors(XminRecord, usage: null, NpgsqlAssemblyAttribute).Should().BeEmpty();
    }

    [Fact]
    public void StructRecord_FindsAndLocksByKey() {
        const string source =
            """
            #nullable enable
            namespace Sample.Domain {
                using Elarion.Sql;

                [SqlRecord("points")]
                public partial record struct Point {
                    [SqlKey] public System.Guid Id { get; init; }
                    public int X { get; init; }
                }
            }
            """;
        const string usage =
            """
            #nullable enable
            namespace Sample.App {
                using Elarion.Sql;
                using Sample.Domain;

                public static class Calls {
                    public static async System.Threading.Tasks.Task Run(ISqlSession sql, System.Guid id, System.Threading.CancellationToken ct) {
                        Point? found = await sql.FindAsync(Point.ByKey(id), ct);
                        Point? held = await sql.FindAsync(Point.ByKey(id), Elarion.Abstractions.Coordination.RowLockMode.NoKeyUpdate, ct);
                    }
                }
            }
            """;

        CompileErrors(source, usage).Should().BeEmpty();
    }

    [Theory]
    [InlineData("await sql.FindAsync(Widget.ByKey(id), ct);")]
    [InlineData("await sql.DeleteAsync(widget, ct);")]
    [InlineData("await sql.OverwriteAsync(widget, ct);")]
    [InlineData("await sql.UpsertAsync(widget, ct);")]
    [InlineData("await sql.UpdateAsync(widget, ct);")]
    public void KeyStatementForARecordWithoutAKey_DoesNotBuild(string call) {
        AssertCallDoesNotBuild(call);
    }

    [Theory]
    [InlineData("await sql.UpsertAsync(order, ct);")]
    [InlineData("await sql.OverwriteAsync(order, ct);")]
    [InlineData("await sql.UpsertAsync(new Event { Name = \"e\" }, ct);")]
    [InlineData("await sql.UpsertManyAsync(new[] { order }, ct);")]
    [InlineData("await sql.UpsertManyAsync(new[] { new Event { Name = \"e\" } }, ct);")]
    public void UpsertOrOverwriteOfAVersionedRecordOrAGeneratedKey_DoesNotBuild(string call) {
        AssertCallDoesNotBuild(call);
    }

    [Theory]
    [InlineData("await sql.UpdateAsync(country, ct);")]
    [InlineData("await sql.UpdateAsync(country, Country.Set.Name(\"x\"));")]
    [InlineData("await sql.DeleteAsync(country, ct);")]
    [InlineData("await sql.FindAsync(Country.ByKey(\"AT\"), 3, ct);")]
    [InlineData("await sql.FindAsync(Country.ByKey(\"AT\"), 3, Elarion.Abstractions.Coordination.RowLockMode.Update, ct);")]
    public void CheckedStatementForARecordWithoutAVersion_DoesNotBuild(string call) {
        AssertCallDoesNotBuild(call);
    }

    [Theory]
    [InlineData("Order.Set.Id(id);")]
    [InlineData("Order.Set.Version(4);")]
    [InlineData("Event.Set.CreatedAt(default);")]
    public void AssignmentOfAKeyGeneratedOrVersionColumn_DoesNotBuild(string call) {
        AssertCallDoesNotBuild(call);
    }

    [Theory]
    [InlineData("public System.Guid? Id { get; init; }", "nullable")]
    [InlineData("public string? Id { get; init; }", "nullable")]
    [InlineData("[SqlJson] public Payload Id { get; init; } = new();", "[SqlJson]")]
    [InlineData("[SqlIgnore] public System.Guid Id { get; init; }", "[SqlIgnore]")]
    public void InvalidKeyProperty_ReportsElsql013(string keyProperty, string reason) {
        var result = Generate(
            $$"""
              #nullable enable
              namespace Sample.Domain {
                  using Elarion.Sql;

                  public sealed record Payload { public int Value { get; init; } }

                  [SqlRecord]
                  public sealed partial record Row {
                      [SqlKey] {{keyProperty}}
                      public string Name { get; init; } = "";
                  }
              }
              """);

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSQL013")
            .Which.GetMessage().Should().Contain(reason);
        // The mapper stays, the key statements do not.
        result.GeneratedTrees.Should().Contain(tree => tree.FilePath.EndsWith("Sample_Domain_Row.SqlMapper.g.cs"));
        GetGenerated(result, "Sample_Domain_Row.SqlRecord.g.cs").Should().NotContain("ByKey");
    }

    [Theory]
    [InlineData("public System.Guid Id { get; init; } [SqlVersion] public int Version { get; init; }", "no [SqlKey]")]
    [InlineData("[SqlKey] public System.Guid Id { get; init; } [SqlVersion] public int Version { get; init; } [SqlVersion] public int Other { get; init; }", "at most one")]
    [InlineData("[SqlKey, SqlVersion] public int Id { get; init; }", "key property")]
    public void InvalidVersionPlacement_ReportsElsql014(string members, string reason) {
        var result = Generate(
            $$"""
              namespace Sample.Domain {
                  using Elarion.Sql;

                  [SqlRecord]
                  public sealed partial record Row {
                      {{members}}
                      public string Name { get; init; } = "";
                  }
              }
              """);

        result.Diagnostics.Where(d => d.Id == "ELSQL014").Should().NotBeEmpty()
            .And.AllSatisfy(d => d.GetMessage().Should().Contain(reason));
    }

    [Theory]
    [InlineData("[SqlVersion] public string Version { get; init; } = \"\";", true)]
    [InlineData("[SqlVersion] public int? Version { get; init; }", true)]
    [InlineData("[SqlVersion] public System.DateTimeOffset Version { get; init; }", true)]
    [InlineData("[SqlVersion, SqlGenerated] public System.DateTimeOffset Version { get; init; }", false)]
    [InlineData("[SqlVersion] public long Version { get; init; }", false)]
    public void VersionType_ReportsElsql015UnlessCountedOrGenerated(string version, bool reported) {
        var result = Generate(
            $$"""
              #nullable enable
              namespace Sample.Domain {
                  using Elarion.Sql;

                  [SqlRecord]
                  public sealed partial record Row {
                      [SqlKey] public System.Guid Id { get; init; }
                      {{version}}
                  }
              }
              """);

        result.Diagnostics.Any(d => d.Id == "ELSQL015").Should().Be(reported);
    }

    [Theory]
    [InlineData("ByKey")]
    [InlineData("Set")]
    public void ReservedKeyMemberName_ReportsElsql011(string member) {
        var result = Generate(
            $$"""
              namespace Sample.Domain {
                  [Elarion.Sql.SqlRecord]
                  public sealed partial record Row {
                      [Elarion.Sql.SqlKey] public System.Guid Id { get; init; }
                      public string {{member}} { get; init; } = "";
                  }
              }
              """);

        result.Diagnostics.Should().ContainSingle(d => d.Id == "ELSQL011")
            .Which.GetMessage().Should().Contain(member);
    }

    [Fact]
    public void IrrelevantEditReusesTrackedOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(
            new SqlRecordMapperGenerator(), Records, "SqlRecords", "SqlMapperRegistration");
    }

    private static void AssertCallDoesNotBuild(string call) {
        var usage =
            $$"""
              #nullable enable
              namespace Sample.App {
                  using Elarion.Sql;
                  using Sample.Domain;

                  public static class Calls {
                      public static async System.Threading.Tasks.Task Run(
                          ISqlSession sql, System.Guid id, Order order, Country country, Widget widget,
                          System.Threading.CancellationToken ct) {
                          {{call}}
                      }
                  }
              }
              """;

        var errors = CompileErrors(Records, usage);

        errors.Should().NotBeEmpty();
        errors.Should().AllSatisfy(error => {
            error.Location.SourceTree!.ToString().Should().Contain("namespace Sample.App");
            error.Location.SourceTree!.GetText().Lines[error.Location.GetLineSpan().StartLinePosition.Line]
                .ToString().Should().Contain(call);
        });
    }

    private static GeneratorDriverRunResult Generate(string source, string? assemblyAttribute = null) {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SqlRecordMapperGenerator().AsSourceGenerator()], parseOptions: ParseOptions);
        return driver.RunGenerators(CreateCompilation(source, null, assemblyAttribute)).GetRunResult();
    }

    private static IReadOnlyList<Diagnostic> CompileErrors(
        string source, string? usage, string? assemblyAttribute = null) {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SqlRecordMapperGenerator().AsSourceGenerator()], parseOptions: ParseOptions);
        driver.RunGeneratorsAndUpdateCompilation(
            CreateCompilation(source, usage, assemblyAttribute), out var output, out var generatorDiagnostics);
        generatorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        return [.. output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
    }

    private static CSharpCompilation CreateCompilation(string source, string? usage, string? assemblyAttribute) {
        var trees = new List<SyntaxTree> { CSharpSyntaxTree.ParseText(source, ParseOptions) };
        if (usage is not null) trees.Add(CSharpSyntaxTree.ParseText(usage, ParseOptions));
        if (assemblyAttribute is not null) trees.Add(CSharpSyntaxTree.ParseText(assemblyAttribute, ParseOptions));

        return CSharpCompilation.Create(
            "SqlKeyStatementsGeneratorTests",
            trees,
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    private static void NoErrors(GeneratorDriverRunResult result) {
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    private static string GetGenerated(GeneratorDriverRunResult result, string fileName) {
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static string Between(string text, string start, string end) {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        from.Should().BeGreaterThanOrEqualTo(0);
        var to = text.IndexOf(end, from, StringComparison.Ordinal);
        return text[from..to];
    }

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
}
