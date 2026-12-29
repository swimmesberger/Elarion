using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// The schema snapshot in the build (spec 0023): the drift check of every record against its table (ELSQL021 to
/// ELSQL026), a snapshot older than the scripts or unreadable switching it off with a warning (ELSQL027, ELSQL028), and
/// the properties of a record from the schema (ELSQL029). The snapshots are written by <see cref="SchemaSnapshot"/>
/// itself, so the generator's reader is tested against the file <c>db snapshot</c> writes.
/// </summary>
public sealed class SqlSchemaSnapshotGeneratorTests {
    private const string NpgsqlAssemblyAttribute =
        "[assembly: Elarion.Sql.UseElarionSql(Provider = Elarion.Sql.SqlProvider.Npgsql)]";

    private const string ScriptText = "CREATE TABLE devices (device_id text PRIMARY KEY);\n";

    // The checksum the runner records for ScriptText.
    private static readonly string ScriptChecksum = Checksum(ScriptText);

    private static readonly SchemaTable Devices = new() {
        Schema = "public",
        Name = "devices",
        Columns = [
            new SchemaColumn { Name = "device_id", Type = "text", Comment = "The device's id, as it reports it." },
            new SchemaColumn { Name = "name", Type = "text" },
            new SchemaColumn { Name = "kind", Type = "text", Default = "'Sensor'::text", Values = ["Sensor", "Gateway"] },
            new SchemaColumn { Name = "mood", Type = "mood", Nullable = true },
            new SchemaColumn { Name = "serial", Type = "int8", Identity = true },
            new SchemaColumn { Name = "installed_at", Type = "timestamptz", Nullable = true },
            new SchemaColumn { Name = "tags", Type = "_text", Nullable = true },
            new SchemaColumn { Name = "version", Type = "int4" }
        ],
        PrimaryKey = ["device_id"],
        UniqueKeys = [["serial"]]
    };

    private static readonly SchemaSnapshot PostgreSql = new() {
        Provider = "postgresql",
        DefaultSchema = "public",
        Streams = [
            new SchemaSnapshotStream {
                HistoryTable = "elarion_schema_history",
                Steps = [new SchemaSnapshotStep("sql", "1", "V1__create_devices.sql", ScriptChecksum)]
            }
        ],
        Tables = [
            Devices,
            new SchemaTable {
                Schema = "public", Name = "device_names", Kind = SchemaTableKind.View,
                Columns = [new SchemaColumn { Name = "name", Type = "text", Nullable = true, NullabilityUnknown = true }]
            },
            new SchemaTable {
                Schema = "public", Name = "notes",
                Columns = [
                    new SchemaColumn { Name = "id", Type = "uuid" },
                    new SchemaColumn { Name = "embedding", Type = "vector", Nullable = true },
                    new SchemaColumn { Name = "half", Type = "halfvec" }
                ],
                PrimaryKey = ["id"]
            },
            new SchemaTable {
                Schema = "public", Name = "settings",
                Columns = [new SchemaColumn { Name = "payload", Type = "jsonb" }, new SchemaColumn { Name = "key", Type = "text" }],
                PrimaryKey = ["key"]
            }
        ],
        Enums = [new SchemaEnum { Schema = "public", Name = "mood", Labels = ["Calm", "Busy"] }]
    };

    private const string Support =
        """
        #nullable enable
        namespace Sample.Domain {
            public enum DeviceKind { Sensor, Gateway }
            public enum Mood { Calm, Busy }
        }
        """;

    [Fact]
    public void AMatchingRecord_HasNoDiagnostic() {
        var result = Generate(Record(
            """
            [SqlRecord("devices")]
            public sealed partial record Device {
                [SqlKey] public required string DeviceId { get; init; }
                public required string Name { get; init; }
                public DeviceKind Kind { get; init; }
                [SqlColumn(TypeName = "mood")] public Mood? Mood { get; init; }
                [SqlGenerated] public long Serial { get; init; }
                public System.DateTimeOffset? InstalledAt { get; init; }
                public string[]? Tags { get; init; }
                [SqlVersion] public int Version { get; init; }
            }

            // A row of a query names no table: it is not checked against one.
            [SqlRecord]
            public sealed partial record DeviceCount {
                public long Count { get; init; }
            }
            """), NpgsqlAssemblyAttribute);

        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void WithoutASnapshot_NothingIsChecked() {
        var result = Generate(Record("""[SqlRecord("nowhere")] public sealed partial record Row { public int Missing { get; init; } }"""),
            useDefaultSnapshot: false);

        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void ATableTheSnapshotLacks_IsReported() {
        Ids(Generate(Record("""[SqlRecord("device")] public sealed partial record Device { public string Name { get; init; } = ""; }""")))
            .Should().Equal("ELSQL021");
    }

    [Fact]
    public void AColumnTheTableLacks_IsReportedOnTheProperty() {
        var result = Generate(Record(
            """
            [SqlRecord("devices")]
            public sealed partial record Device {
                public string Name { get; init; } = "";
                public string? Colour { get; init; }
            }
            """));

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL022");
        diagnostic.GetMessage().Should().Contain("'colour'").And.Contain("public.devices");
        diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().BeGreaterThan(0);
    }

    [Theory]
    [InlineData("public int Name { get; init; }", "ELSQL023")]
    [InlineData("public int Serial { get; init; }", "ELSQL023")]
    [InlineData("public System.DateTime? InstalledAt { get; init; }", null)]
    [InlineData("public long Version { get; init; }", null)]
    [InlineData("public System.Guid[]? Tags { get; init; }", "ELSQL023")]
    [InlineData("public string? Mood { get; init; }", "ELSQL023")]
    [InlineData("[SqlColumn(TypeName = \"mood\")] public string? Mood { get; init; }", null)]
    public void AType_IsCheckedAgainstTheColumn(string property, string? expected) {
        var result = Generate(Record(
            $$"""
              [SqlRecord("devices")]
              public sealed partial record Device {
                  {{property}}
              }
              """), NpgsqlAssemblyAttribute);

        Ids(result).Should().Equal(expected is null ? [] : [expected]);
    }

    [Theory]
    [InlineData("public System.DateTimeOffset InstalledAt { get; init; }", "is not nullable")]
    [InlineData("public string? Name { get; init; }", "is nullable")]
    [InlineData("[SqlGenerated] public long? Serial { get; init; }", null)]
    [InlineData("[SqlKey] public required string DeviceId { get; init; }", null)]
    public void Nullability_IsCheckedAgainstTheColumn(string property, string? expected) {
        var result = Generate(Record(
            $$"""
              [SqlRecord("devices")]
              public sealed partial record Device {
                  {{property}}
              }
              """));

        if (expected is null) {
            result.Diagnostics.Should().BeEmpty();
            return;
        }

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL024");
        diagnostic.GetMessage().Should().Contain(expected);
    }

    [Theory]
    [InlineData("Install?", null)]
    [InlineData("Install", "is not nullable")]
    public void AColumnOfANullableValueObject_MayAllowNull(string type, string? expected) {
        // Regression: a nullable value object is stored as all of its columns NULL, so its members may map nullable
        // columns although they are not nullable themselves.
        var result = Generate(Record(
            $$"""
              public readonly record struct Install(System.DateTimeOffset At);

              [SqlRecord("devices")]
              public sealed partial record Device {
                  [SqlEmbedded(Prefix = "installed_")] public {{type}} Installed { get; init; }
              }
              """));

        if (expected is null) {
            result.Diagnostics.Should().BeEmpty();
            return;
        }

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL024");
        diagnostic.GetMessage().Should().Contain(expected);
    }

    [Fact]
    public void AViewColumnWhoseNullabilityIsUnknown_IsNotCheckedForNullability() {
        // A view column the plan cannot prove either way (ADR-0178); a known one is checked, see
        // SqlReadSurfaceDriftGeneratorTests.
        Generate(Record("""[SqlRecord("device_names")] public sealed partial record DeviceName { public string Name { get; init; } = ""; }"""))
            .Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("[SqlKey] public required string Name { get; init; }", "ELSQL025")]
    [InlineData("[SqlKey] public long Serial { get; init; }", null)]
    public void AKey_MustBeThePrimaryKeyOrAUniqueKey(string property, string? expected) {
        var result = Generate(Record(
            $$"""
              [SqlRecord("devices")]
              public sealed partial record Device {
                  {{property}}
              }
              """));

        Ids(result).Should().Equal(expected is null ? [] : [expected]);
    }

    [Fact]
    public void AnEnumStoredByName_IsCheckedAgainstTheValuesTheColumnAllows() {
        var result = Generate(
            """
            #nullable enable
            namespace Sample.Domain {
                using Elarion.Sql;

                public enum DeviceKind { Sensor, Relay }
                public enum Mood { Calm, Busy, Asleep }

                [SqlRecord("devices")]
                public sealed partial record Device {
                    public DeviceKind Kind { get; init; }
                    [SqlColumn(TypeName = "mood")] public Mood? Mood { get; init; }
                }
            }
            """, NpgsqlAssemblyAttribute);

        var messages = result.Diagnostics.Select(d => $"{d.Id}: {d.GetMessage()}").ToList();
        messages.Should().HaveCount(2);
        messages[0].Should().StartWith("ELSQL026").And.Contain("allows (Sensor, Gateway)").And.Contain("refuses Relay")
            .And.Contain("cannot read Gateway");
        messages[1].Should().StartWith("ELSQL026").And.Contain("has the labels (Calm, Busy)").And.Contain("refuses Asleep");
    }

    [Fact]
    public void AStaleSnapshot_WarnsOnce_AndSwitchesTheDriftCheckOff() {
        var result = Generate(Record("""[SqlRecord("devices")] public sealed partial record Device { public int Name { get; init; } }"""),
            scripts: [("V1__create_devices.sql", ScriptText), ("V2__add_colour.sql", "ALTER TABLE devices ADD colour text;")]);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL027");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage().Should().Contain("'V2__add_colour.sql' was added or changed").And.Contain("db snapshot");
    }

    [Fact]
    public void AScriptChangedSinceTheSnapshot_MakesItStale_AndOtherSqlFilesDoNot() {
        var result = Generate(Record("""[SqlRecord("devices")] public sealed partial record Device { public string Name { get; init; } = ""; }"""),
            scripts: [("V1__create_devices.sql", ScriptText + "-- edited\r\n"), ("find_devices.sql", "SELECT 1")]);

        result.Diagnostics.Select(d => d.GetMessage()).Should().ContainSingle()
            .Which.Should().Contain("'V1__create_devices.sql' was added or changed");
    }

    [Fact]
    public void AScriptWithOnlyAnotherLineEnding_IsNotStale() {
        var result = Generate(Record("""[SqlRecord("devices")] public sealed partial record Device { public string Name { get; init; } = ""; }"""),
            scripts: [("V1__create_devices.sql", "﻿" + ScriptText.Replace("\n", "\r\n"))]);

        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void AnUnreadableSnapshot_Warns_AndSwitchesTheDriftCheckOff() {
        var result = Generate(Record("""[SqlRecord("devices")] public sealed partial record Device { public int Name { get; init; } }"""),
            snapshotText: "<<<<<<< HEAD\n{}");

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL028");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage().Should().Contain("invalid JSON at line 1");
    }

    [Fact]
    public void OnSqlite_TheDeclaredTypesAffinityIsChecked() {
        var snapshot = new SchemaSnapshot {
            Provider = "sqlite",
            Tables = [
                new SchemaTable {
                    Name = "devices",
                    Columns = [
                        new SchemaColumn { Name = "id", Type = "INTEGER", Identity = true },
                        new SchemaColumn { Name = "name", Type = "TEXT" },
                        new SchemaColumn { Name = "seen_at", Type = "DATETIME", Nullable = true },
                        new SchemaColumn { Name = "count", Type = "INTEGER" }
                    ],
                    PrimaryKey = ["id"]
                }
            ]
        };

        var result = Generate(Record(
            """
            [SqlRecord("devices")]
            public sealed partial record Device {
                [SqlKey, SqlGenerated] public long Id { get; init; }
                public string Name { get; init; } = "";
                public System.DateTime? SeenAt { get; init; }
                public string Count { get; init; } = "";
            }
            """), snapshot: snapshot, scripts: []);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL023");
        diagnostic.GetMessage().Should().Contain("'devices.count' of type 'INTEGER'");
    }

    [Fact]
    public void ARecordFromTheSchema_GetsAPropertyForEveryColumnItDoesNotDeclare() {
        const string records =
            """
            [SqlRecord("devices", FromSchema = true, Omit = ["mood"])]
            public sealed partial record Device {
                public DeviceKind Kind { get; init; }
            }
            """;
        const string usage =
            """
            namespace Sample.Usage {
                using Sample.Domain;

                public static class Use {
                    public static Device Create() => new() {
                        DeviceId = "d-1", Name = "Boiler", Kind = DeviceKind.Gateway, InstalledAt = System.DateTimeOffset.UtcNow,
                        Tags = ["hot"]
                    };

                    public static string Statement() => Device.Select.ToString();
                }
            }
            """;
        var result = Generate(Record(records), NpgsqlAssemblyAttribute);

        var properties = Generated(result, "Sample_Domain_Device.SqlSchema.g.cs");
        properties.Should().Contain("/// The device's id, as it reports it.");
        properties.Should().Contain("public required string DeviceId { get; init; }");
        properties.Should().Contain("public required string Name { get; init; }");
        properties.Should().Contain("public long Serial { get; init; }");
        properties.Should().Contain("public global::System.DateTimeOffset? InstalledAt { get; init; }");
        properties.Should().Contain("public string[]? Tags { get; init; }");
        properties.Should().Contain("public int Version { get; init; }");
        properties.Should().NotContain("Kind").And.NotContain("Mood");

        var record = Generated(result, "Sample_Domain_Device.SqlRecord.g.cs");
        record.Should().Contain("ISqlVersionedRecord<Device, global::Sample.Domain.DeviceSqlKey, int>");
        var mapper = Generated(result, "Sample_Domain_Device.SqlMapper.g.cs");
        mapper.Should().Contain("UPDATE devices SET kind = @kind, name = @name, installed_at = @installed_at, tags = @tags, version = version + 1 WHERE device_id = @device_id AND version = @version");
        mapper.Should().Contain("INSERT INTO devices (kind, device_id, name, installed_at, tags, version)");

        CompileErrors(Record(records), usage, NpgsqlAssemblyAttribute).Should().BeEmpty();
    }

    [Fact]
    public void ARecordFromTheSchema_WithoutASnapshot_Warns_AndKeepsTheBuildGoing() {
        var withoutSnapshot = Generate(Record(
            """
            [SqlRecord("devices", FromSchema = true)] public sealed partial record Device;
            [SqlRecord("devices", FromSchema = true)] public sealed partial record DeviceName { public string Name { get; init; } = ""; }
            """), useDefaultSnapshot: false);
        var stale = Generate(Record("""[SqlRecord("sensors", FromSchema = true)] public sealed partial record Sensor;"""),
            scripts: [("V2__create_sensors.sql", "CREATE TABLE sensors (id int);")]);

        withoutSnapshot.Diagnostics.Select(d => (d.Id, d.Severity)).Should().Equal(
            ("ELSQL030", DiagnosticSeverity.Warning), ("ELSQL030", DiagnosticSeverity.Warning));
        withoutSnapshot.GeneratedTrees.Select(tree => Path.GetFileName(tree.FilePath)).Should()
            .Contain("Sample_Domain_DeviceName.SqlMapper.g.cs").And.NotContain("Sample_Domain_Device.SqlMapper.g.cs");
        stale.Diagnostics.Select(d => d.Id).Should().BeEquivalentTo("ELSQL027", "ELSQL030");
        stale.Diagnostics.Single(d => d.Id == "ELSQL030").GetMessage().Should().Contain("has no table 'sensors'");
    }

    [Fact]
    public void ARecordFromTheSchema_WithATableTheCurrentSnapshotLacks_OrAColumnItCannotMap_IsAnError() {
        var missing = Generate(Record("""[SqlRecord("sensors", FromSchema = true)] public sealed partial record Sensor;"""));
        var json = Generate(Record("""[SqlRecord("settings", FromSchema = true)] public sealed partial record Setting;"""));

        missing.Diagnostics.Select(d => d.Id).Should().Equal("ELSQL021");
        var unmapped = json.Diagnostics.Should().ContainSingle().Which;
        unmapped.Id.Should().Be("ELSQL029");
        unmapped.GetMessage().Should().Contain("'payload' has the type 'jsonb'");
        json.GeneratedTrees.Should().NotContain(tree => tree.FilePath.EndsWith("Setting.SqlMapper.g.cs", StringComparison.Ordinal));
    }

    // Spec 0166, FR-023.
    [Fact]
    public void ARecordFromTheSchema_ReadsAVectorColumnAsAFloatArray_AndWritesItAsAVector() {
        const string record = """[SqlRecord("notes", FromSchema = true)] public sealed partial record Note;""";

        var result = Generate(Record(record), NpgsqlAssemblyAttribute);

        result.Diagnostics.Should().BeEmpty();
        Generated(result, "Sample_Domain_Note.SqlSchema.g.cs").Should()
            .Contain("public float[]? Embedding { get; init; }").And.Contain("public required float[] Half { get; init; }");
        Generated(result, "Sample_Domain_Note.SqlMapper.g.cs").Should()
            .MatchRegex(@"DataTypeName = ""vector"";").And.MatchRegex(@"DataTypeName = ""halfvec"";");
        CompileErrors(Record(record), "", NpgsqlAssemblyAttribute).Should().BeEmpty();

        // A declared property that names the type matches the column, one without the name does not.
        Generate(Record("""
            [SqlRecord("notes")]
            public sealed partial record Note {
                [SqlKey] public System.Guid Id { get; init; }
                [SqlColumn(TypeName = "vector")] public float[]? Embedding { get; init; }
                public float[] Half { get; init; } = [];
            }
            """), NpgsqlAssemblyAttribute).Diagnostics.Should().ContainSingle().Which.GetMessage().Should().Contain("halfvec");
    }

    [Fact]
    public void ARecordFromTheSchema_DeclaresAJsonColumnItself() {
        var records =
            """
            public sealed record Payload(string Value);

            [SqlRecord("settings", FromSchema = true)]
            public sealed partial record Setting {
                [SqlJson] public required Payload Payload { get; init; }
            }
            """;

        var result = Generate(Record(records));

        result.Diagnostics.Should().BeEmpty();
        Generated(result, "Sample_Domain_Setting.SqlSchema.g.cs").Should().Contain("public required string Key { get; init; }");
        Generated(result, "Sample_Domain_Setting.SqlRecord.g.cs").Should().Contain("ISqlKeyedRecord<Setting, global::Sample.Domain.SettingSqlKey>");
    }

    [Fact]
    public void ARecordFromTheSchema_OnSqlite_TakesTheRowIdAsAGeneratedKey() {
        var snapshot = new SchemaSnapshot {
            Provider = "sqlite",
            Tables = [
                new SchemaTable {
                    Name = "notes",
                    Columns = [
                        new SchemaColumn { Name = "id", Type = "INTEGER", Identity = true },
                        new SchemaColumn { Name = "body", Type = "TEXT" },
                        new SchemaColumn { Name = "written_at", Type = "DATETIME", Nullable = true },
                        new SchemaColumn { Name = "flagged", Type = "BOOLEAN" }
                    ],
                    PrimaryKey = ["id"]
                }
            ]
        };

        var result = Generate(Record("""[SqlRecord("notes", FromSchema = true)] public sealed partial record Note;"""), snapshot: snapshot, scripts: []);

        var properties = Generated(result, "Sample_Domain_Note.SqlSchema.g.cs");
        properties.Should().Contain("public long Id { get; init; }");
        properties.Should().Contain("public required string Body { get; init; }");
        properties.Should().Contain("public global::System.DateTimeOffset? WrittenAt { get; init; }");
        properties.Should().Contain("public required bool Flagged { get; init; }");
        Generated(result, "Sample_Domain_Note.SqlMapper.g.cs").Should().Contain("INSERT INTO notes (body, written_at, flagged)");
    }

    [Fact]
    public void ARecordFromTheSchema_RefusesAPropertyNameThatCollides() {
        var result = Generate(Record(
            """
            [SqlRecord("devices", FromSchema = true, Omit = ["mood"])]
            public sealed partial record Device {
                public string Describe() => "";
                public int Name() => 0;
            }
            """), NpgsqlAssemblyAttribute);

        var diagnostic = result.Diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("ELSQL029");
        diagnostic.GetMessage().Should().Contain("'Name' for the column 'name' collides");
    }

    private static string Record(string body) {
        return Support + $$"""

                           namespace Sample.Domain {
                               using Elarion.Sql;

                               {{body}}
                           }
                           """;
    }

    private static IReadOnlyList<string> Ids(GeneratorDriverRunResult result) {
        return [.. result.Diagnostics.Select(d => d.Id)];
    }

    private static GeneratorDriverRunResult Generate(string source, string? assemblyAttribute = null,
        SchemaSnapshot? snapshot = null, string? snapshotText = null,
        IReadOnlyList<(string Name, string Text)>? scripts = null, bool useDefaultSnapshot = true) {
        return Driver(snapshot, snapshotText, scripts, useDefaultSnapshot)
            .RunGenerators(CreateCompilation(source, null, assemblyAttribute)).GetRunResult();
    }

    private static IReadOnlyList<Diagnostic> CompileErrors(string source, string usage, string? assemblyAttribute) {
        Driver(null, null, null, true).RunGeneratorsAndUpdateCompilation(
            CreateCompilation(source, usage, assemblyAttribute), out var output, out var generatorDiagnostics);
        generatorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return [.. output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
    }

    private static GeneratorDriver Driver(SchemaSnapshot? snapshot, string? snapshotText,
        IReadOnlyList<(string Name, string Text)>? scripts, bool useDefaultSnapshot) {
        var files = new List<AdditionalText>();
        var text = snapshotText ?? (snapshot ?? (useDefaultSnapshot ? PostgreSql : null))?.ToJson();
        if (text is not null) files.Add(new InMemoryText("/app/" + SchemaSnapshot.FileName, text));
        foreach (var (name, content) in scripts ?? [("V1__create_devices.sql", ScriptText)])
            files.Add(new InMemoryText("/app/Migrations/" + name, content));

        return CSharpGeneratorDriver.Create(
            [new SqlRecordMapperGenerator().AsSourceGenerator()], files, ParseOptions);
    }

    private static string Generated(GeneratorDriverRunResult result, string fileName) {
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return result.GeneratedTrees
            .Single(tree => string.Equals(Path.GetFileName(tree.FilePath), fileName, StringComparison.Ordinal))
            .GetText()
            .ToString();
    }

    private static CSharpCompilation CreateCompilation(string source, string? usage, string? assemblyAttribute) {
        var trees = new List<SyntaxTree> { CSharpSyntaxTree.ParseText(source, ParseOptions) };
        if (usage is not null) trees.Add(CSharpSyntaxTree.ParseText(usage, ParseOptions));
        if (!string.IsNullOrEmpty(assemblyAttribute)) trees.Add(CSharpSyntaxTree.ParseText(assemblyAttribute, ParseOptions));

        return CSharpCompilation.Create(
            "SqlSchemaSnapshotGeneratorTests",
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

    private static string Checksum(string text) {
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    }

    private sealed class InMemoryText(string path, string text) : AdditionalText {
        public override string Path { get; } = path;

        public override SourceText GetText(CancellationToken cancellationToken = default) {
            return SourceText.From(text);
        }
    }
}
