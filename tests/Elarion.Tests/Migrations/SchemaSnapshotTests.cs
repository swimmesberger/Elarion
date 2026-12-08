using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The schema snapshot (ADR-0150) without a database: its file layout, how a name resolves, the comparison the drift
/// check runs, and how a snapshot older than the plan is noticed.
/// </summary>
public sealed class SchemaSnapshotTests {
    private static readonly SchemaSnapshot Sample = new() {
        Provider = "postgresql",
        DefaultSchema = "public",
        Streams = [
            new SchemaSnapshotStream {
                Name = "Contacts", Schema = "contacts", HistoryTable = "elarion_schema_history",
                Steps = [new SchemaSnapshotStep("sql", "1", "V1__create_people.sql", "abc")]
            },
            new SchemaSnapshotStream {
                HistoryTable = "elarion_schema_history",
                Steps = [new SchemaSnapshotStep("code", "2", "Backfill", null), new SchemaSnapshotStep("sql", null, "R__view.sql", "def")]
            }
        ],
        Tables = [
            new SchemaTable {
                Schema = "contacts", Name = "people", Stream = "Contacts", Comment = "A person.",
                Columns = [
                    new SchemaColumn { Name = "id", Type = "int8", Identity = true },
                    new SchemaColumn { Name = "name", Type = "text", Comment = "The full name." },
                    new SchemaColumn { Name = "kind", Type = "text", Default = "'Lead'::text", Values = ["Lead", "Customer"] },
                    new SchemaColumn { Name = "email", Type = "text", Nullable = true }
                ],
                PrimaryKey = ["id"],
                UniqueKeys = [["email"]],
                UniqueConstraints = [
                    new SchemaUniqueConstraint { Name = "people_pkey", Columns = ["id"], Primary = true },
                    new SchemaUniqueConstraint { Name = "ux_people_email", Columns = ["email"] },
                    new SchemaUniqueConstraint { Name = "ux_people_name", Partial = true }
                ]
            },
            new SchemaTable {
                Schema = "public", Name = "people_view", Kind = SchemaTableKind.View,
                Columns = [
                    new SchemaColumn { Name = "id", Type = "int8" },
                    new SchemaColumn { Name = "email", Type = "text", Nullable = true },
                    new SchemaColumn { Name = "total", Type = "numeric", Nullable = true, NullabilityUnknown = true }
                ]
            }
        ],
        Enums = [new SchemaEnum { Schema = "public", Name = "mood", Labels = ["sad", "happy"] }]
    };

    [Fact]
    public void ToJson_RoundTrips_AndLeavesDefaultsOut() {
        var json = Sample.ToJson();

        var read = SchemaSnapshot.Parse(json);

        read.ToJson().Should().Be(json);
        read.Tables[0].Columns[2].Values.Should().Equal("Lead", "Customer");
        read.Tables[1].Kind.Should().Be(SchemaTableKind.View);
        read.Streams[1].Name.Should().BeNull();
        read.Enums[0].Labels.Should().Equal("sad", "happy");
        read.Tables[0].UniqueConstraints.Should().BeEquivalentTo(Sample.Tables[0].UniqueConstraints, options => options.WithStrictOrdering());
        read.Tables[1].UniqueConstraints.Should().BeEmpty();
        json.Should().StartWith("{\n  \"format\": 2,").And.EndWith("}\n").And.NotContain("\r");
        json.Should().NotContain("\"identity\": false").And.NotContain("\"generated\"");
        json.Should().NotContain("\"statements\"", "a snapshot that describes no statement leaves the key out");
        read.Statements.Should().BeNull();
    }

    [Fact]
    public void ToJson_RoundTripsTheDescribedStatements() {
        var snapshot = Sample with {
            Statements = [
                new SchemaStatement {
                    Text = "SELECT id, email, count(*) OVER () AS total FROM contacts.people WHERE id = ANY(@p0)",
                    Parameters = ["_int8"],
                    Columns = [
                        new SchemaStatementColumn { Name = "id", Type = "int8", Nullable = false, Table = "contacts.people", Column = "id" },
                        new SchemaStatementColumn { Name = "email", Type = "text", Nullable = true, Table = "contacts.people", Column = "email" },
                        new SchemaStatementColumn { Name = "total", Type = "int8" }
                    ]
                },
                new SchemaStatement {
                    Text = "SELECT phone FROM contacts.people",
                    Error = new SchemaStatementError("42703", "column \"phone\" does not exist")
                }
            ]
        };
        var json = snapshot.ToJson();

        var read = SchemaSnapshot.Parse(json);

        read.ToJson().Should().Be(json);
        read.Statements.Should().HaveCount(2);
        read.Statements![0].Parameters.Should().Equal("_int8");
        read.Statements[0].Columns[2].Should().BeEquivalentTo(
            new SchemaStatementColumn { Name = "total", Type = "int8" }, "a computed column has no origin");
        read.Statements[1].Error.Should().Be(new SchemaStatementError("42703", "column \"phone\" does not exist"));
        SchemaSnapshot.Parse((Sample with { Statements = [] }).ToJson()).Statements.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void Undescribed_NamesTheStatementsTheSnapshotDoesNotHold() {
        var snapshot = Sample with { Statements = [new SchemaStatement { Text = "SELECT 1" }] };

        ElarionCommands.Undescribed(new Statements("SELECT 1", "SELECT\n  2"), snapshot)
            .Should().Equal("statement not described: SELECT 2");
        ElarionCommands.Undescribed(new Statements("SELECT 2"), Sample)
            .Should().BeEmpty("a snapshot without statements comes from a provider that describes none");
        ElarionCommands.Undescribed(null, snapshot).Should().BeEmpty();
    }

    [Fact]
    public void ToJson_RoundTripsAViewColumnsNullability_AndLeavesAnUnknownOneOut() {
        var json = Sample.ToJson();

        var view = SchemaSnapshot.Parse(json).Tables[1].Columns;

        view.Select(c => (c.Name, c.Nullable, c.NullabilityUnknown)).Should().Equal(
            ("id", false, false), ("email", true, false), ("total", true, true));
        json.Should().Contain("\"name\": \"total\",\n          \"type\": \"numeric\"\n        }",
            "a view column whose nullability is not known has no 'nullable' (ADR-0178)");
    }

    [Fact]
    public void Parse_ReadsFormat1_WithEveryViewColumnsNullabilityUnknown() {
        var json = Sample.ToJson().Replace("\"format\": 2,", "\"format\": 1,", StringComparison.Ordinal);

        var read = SchemaSnapshot.Parse(json);

        read.Tables[1].Columns.Should().OnlyContain(c => c.Nullable && c.NullabilityUnknown,
            "format 1 knew no view column's nullability, and wrote 'nullable' for each");
        read.Tables[0].Columns.Should().OnlyContain(c => !c.NullabilityUnknown);
        read.Tables[0].FindColumn("name")!.Nullable.Should().BeFalse();
    }

    [Fact]
    public void Parse_RefusesAnotherFormat() {
        var act = () => SchemaSnapshot.Parse("""{ "format": 3, "provider": "sqlite" }""");

        act.Should().Throw<FormatException>().WithMessage("*format 3*formats 1 to 2*db snapshot*");
    }

    [Theory]
    [InlineData("people_view", "people_view")]
    [InlineData("contacts.people", "people")]
    [InlineData("\"contacts\".\"PEOPLE\"", "people")]
    public void FindTable_ResolvesAnUnqualifiedNameAgainstTheDefaultSchema(string name, string expected) {
        Sample.FindTable(name)!.Name.Should().Be(expected);
    }

    [Fact]
    public void FindTable_DoesNotLookOutsideTheDefaultSchema() {
        Sample.FindTable("people").Should().BeNull();
    }

    [Fact]
    public void Compare_FindsNothingBetweenEqualSchemas() {
        SchemaDrift.Compare(Sample, SchemaSnapshot.Parse(Sample.ToJson())).Should().BeEmpty();
    }

    [Fact]
    public void Compare_NamesEveryDifference() {
        var people = Sample.Tables[0];
        var actual = Sample with {
            Tables = [
                people with {
                    Columns = [
                        people.Columns[0] with { Identity = false },
                        people.Columns[1] with { Type = "varchar" },
                        people.Columns[2] with { Values = ["Lead"] },
                        people.Columns[3] with { Nullable = false },
                        new SchemaColumn { Name = "phone", Type = "text", Nullable = true }
                    ],
                    UniqueKeys = [],
                    // Comments and defaults are not compared.
                    Comment = "changed"
                },
                new SchemaTable { Schema = "public", Name = "extra" }
            ],
            Enums = [new SchemaEnum { Schema = "public", Name = "mood", Labels = ["sad"] }]
        };

        var differences = SchemaDrift.Compare(Sample, actual).Select(d => d.Message).ToList();

        differences.Should().BeEquivalentTo([
            "column contacts.people.id is not an identity column in the database, in the snapshot.",
            "column contacts.people.name has the type varchar in the database, text in the snapshot.",
            "column contacts.people.kind allows (Lead) in the database, (Lead, Customer) in the snapshot.",
            "column contacts.people.email is NOT NULL in the database, nullable in the snapshot.",
            "column contacts.people.phone is in the database but not in the snapshot.",
            "contacts.people lacks the unique key (email) in the database.",
            "view public.people_view is missing from the database.",
            "table public.extra is in the database but not in the snapshot.",
            "enum type public.mood has the labels (sad) in the database, (sad, happy) in the snapshot."
        ]);
    }

    [Fact]
    public void Stale_NamesTheStepsAddedOrChangedSinceTheSnapshot() {
        var plan = new List<MigrationStreamInfo> {
            new() {
                Name = "Contacts", Schema = "contacts", History = new MigrationHistoryLocation { Schema = "contacts", TableName = "elarion_schema_history" },
                Steps = [Step("sql", "1", "V1__create_people.sql", "abc", "Contacts"), Step("sql", "2", "V2__add_email.sql", "123", "Contacts")]
            },
            new() {
                History = new MigrationHistoryLocation { TableName = "elarion_schema_history" },
                Steps = [Step("code", "2", "Backfill", null, null), Step("sql", null, "R__view.sql", "changed", null)]
            }
        };

        ElarionCommands.Stale(plan, Sample).Should().Equal(
            "[Contacts] V2__add_email.sql is not in the schema snapshot.",
            "R__view.sql changed since the schema snapshot was written.");
    }

    [Theory]
    [InlineData("AddStatusToOrders", "add_status_to_orders")]
    [InlineData("add status to orders", "add_status_to_orders")]
    [InlineData("HTTPRequests v2", "http_requests_v2")]
    [InlineData("  --  ", "")]
    public void ScriptDescription_SnakeCasesTheName(string name, string expected) {
        ElarionCommands.ScriptDescription(name).Should().Be(expected);
    }

    [Theory]
    [InlineData("CHECK ((kind = ANY (ARRAY['Sensor'::text, 'Gateway'::text])))", new[] { "Sensor", "Gateway" })]
    [InlineData("CHECK (((kind)::text = ANY ((ARRAY['a'::character varying, 'it''s'::character varying])::text[])))", new[] { "a", "it's" })]
    [InlineData("CHECK ((kind = 'Only'::text))", new[] { "Only" })]
    [InlineData("CHECK ((amount > (0)::numeric))", null)]
    public void PostgreSqlCheckValues_ReadsTheValuesACheckAllows(string definition, string[]? expected) {
        var values = PostgreSqlMigrationDatabaseTools.CheckValues(definition);

        if (expected is null) values.Should().BeNull();
        else values.Should().Equal(expected);
    }

    [Fact]
    public void SqliteCheckValues_ReadsEveryColumnCheck() {
        var values = SqliteMigrationDatabaseTools.CheckValues(
            """
            CREATE TABLE devices (
              id TEXT PRIMARY KEY,
              kind TEXT NOT NULL CHECK (kind IN ('Sensor', 'Gateway')),
              "state" TEXT CHECK ("state" in ('on','off')),
              amount INTEGER CHECK (amount > 0)
            )
            """);

        values.Keys.Should().BeEquivalentTo("kind", "state");
        values["kind"].Should().Equal("Sensor", "Gateway");
        values["state"].Should().Equal("on", "off");
    }

    private static MigrationStepInfo Step(string kind, string? version, string name, string? checksum, string? stream) {
        return new MigrationStepInfo {
            Kind = kind, Version = version, Name = name, Description = name, Checksum = checksum, Stream = stream
        };
    }

    private sealed class Statements(params string[] texts) : ISchemaStatementSource {
        IReadOnlyCollection<string> ISchemaStatementSource.Statements => texts;
    }
}
