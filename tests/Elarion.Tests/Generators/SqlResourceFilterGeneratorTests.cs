using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Elarion.Tests.Generators;

/// <summary>
/// Spec 0138 in the SQL generator: what a <c>[ResourceFilter]</c> class over a <c>[SqlRecord]</c> becomes, that it compiles for an internal
/// record and for one whose columns come from the schema, and each reason of ELSQL080.
/// </summary>
public sealed class SqlResourceFilterGeneratorTests {
    private const string Contact =
        """
        [SqlRecord("contacts")]
        internal sealed partial record Contact {
            [SqlKey] public required Guid Id { get; init; }
            public Guid? OwnerId { get; init; }
            public required string TenantId { get; init; }
            public required DateTimeOffset CreatedAt { get; init; }
        }
        """;

    [Fact]
    public void AFilter_BecomesARule_AndTwoMethods() {
        var (generated, diagnostics) = Run(Contact +
            """

            [ResourceFilter<Contact>(
                OwnerProperty = nameof(Contact.OwnerId), TenantProperty = "TenantId", TenantClaimType = "org",
                Shared = true, ResourceTypeName = "contact \"x\"", BypassPermission = "contacts.manage", BypassRole = "Admin",
                Allow = [nameof(Everyone)], Require = [nameof(Everyone)])]
            public sealed partial class ContactAccess {
                private static SqlStatement Everyone(SqlResourceRequest<Contact> request) => SqlRows.All;
            }
            """);

        diagnostics.Should().BeEmpty();
        generated.Should()
            .Contain("partial class ContactAccess : global::Elarion.Sql.ISqlResourceFilter<global::App.Contact>")
            .And.Contain("Id = new(global::App.Contact.SqlColumns.Id, global::Elarion.Sql.SqlResourceValueKind.Guid),")
            .And.Contain("Owner = new(global::App.Contact.SqlColumns.OwnerId, global::Elarion.Sql.SqlResourceValueKind.Guid),")
            .And.Contain("Tenant = new(global::App.Contact.SqlColumns.TenantId, global::Elarion.Sql.SqlResourceValueKind.String),")
            .And.Contain("TenantClaimType = \"org\",")
            .And.Contain("SharedWith = global::Elarion.Authorization.PostgreSql.ResourceGrantSql.SharedWith,")
            .And.Contain("ResourceTypeName = \"contact \\\"x\\\"\",")
            .And.Contain("BypassPermission = \"contacts.manage\",")
            .And.Contain("BypassRole = \"Admin\",")
            .And.Contain("Allow = [Everyone],")
            .And.Contain("Require = [Everyone],")
            .And.Contain(" Allows(").And.Contain(" Denies(");
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(", TenantProperty = \"TenantId\"", false)]
    [InlineData(", Allow = [nameof(Everyone)]", false)]
    [InlineData(", Require = [nameof(Everyone)]", false)]
    public void Spec0143_FR004_OnlyARuleWithACompleteAnswer_IsAskedForAPrincipal(string arguments, bool offered) {
        var (generated, diagnostics) = Run(Contact +
            $$"""

              [ResourceFilter<Contact>(OwnerProperty = "OwnerId", Shared = true{{arguments}})]
              public sealed partial class ContactAccess {
                  private static SqlStatement Everyone(SqlResourceRequest<Contact> request) => SqlRows.All;
              }
              """);

        diagnostics.Should().BeEmpty();
        foreach (var part in new[] { " AllowsPrincipal<TKey>(", " DeniesPrincipal<TKey>(", "ResourceGrantSql.SharedWithPrincipal," })
            generated.Contains(part, StringComparison.Ordinal).Should().Be(offered);
    }

    [Fact]
    public void ARecordFromTheSchema_LearnsItsColumnsFirst() {
        var snapshot = new SchemaSnapshot {
            Provider = "postgresql", DefaultSchema = "public",
            Tables = [
                new SchemaTable {
                    Schema = "public", Name = "notes",
                    Columns = [
                        new SchemaColumn { Name = "id", Type = "uuid" }, new SchemaColumn { Name = "owner_id", Type = "uuid" }
                    ],
                    PrimaryKey = ["id"]
                }
            ]
        };

        var (generated, diagnostics) = Run(
            """
            [SqlRecord("notes", FromSchema = true)]
            public sealed partial record Note;

            [ResourceFilter<Note>(OwnerProperty = nameof(Note.OwnerId))]
            public sealed partial class NoteAccess;
            """, snapshot);

        diagnostics.Should().BeEmpty();
        generated.Should().Contain("Owner = new(global::App.Note.SqlColumns.OwnerId, global::Elarion.Sql.SqlResourceValueKind.Guid),");
    }

    [Theory]
    [InlineData("OwnerProperty = \"Nope\"", "", "OwnerProperty names 'Nope'")]
    [InlineData("OwnerProperty = \"CreatedAt\"", "", "it is a Guid, a string, an int or a long")]
    [InlineData("IdProperty = \"Nope\", OwnerProperty = \"OwnerId\"", "", "IdProperty names 'Nope'")]
    [InlineData("BypassRole = \"Admin\"", "", "declares no rule")]
    [InlineData("Allow = [\"Nope\"]", "", "Allow names 'Nope'")]
    [InlineData("Require = [\"M\"]", "private SqlStatement M(SqlResourceRequest<Contact> r) => SqlRows.All;",
        "Require names 'M'")]
    [InlineData("Allow = [\"M\"]", "private static SqlStatement? M() => null;", "Allow names 'M'")]
    public void AMistake_IsElsql080(string arguments, string body, string reason) {
        var (generated, diagnostics) = Run(Contact + $$"""

            [ResourceFilter<Contact>({{arguments}})]
            public sealed partial class ContactAccess { {{body}} }
            """, compile: false);

        diagnostics.Should().ContainSingle(d => d.Id == "ELSQL080").Which.GetMessage().Should().Contain(reason);
        generated.Should().NotContain("ISqlResourceFilter");
    }

    [Theory]
    [InlineData("public sealed class ContactAccess;", "must be partial")]
    [InlineData("public static partial class ContactAccess;", "must be partial")]
    [InlineData("public sealed partial class ContactAccess<T>;", "must be partial")]
    public void AClassTheGeneratorCannotComplete_IsElsql080(string declaration, string reason) {
        var (_, diagnostics) = Run(
            Contact + "\n[ResourceFilter<Contact>(OwnerProperty = \"OwnerId\")]\n" + declaration, compile: false);

        diagnostics.Should().ContainSingle(d => d.Id == "ELSQL080").Which.GetMessage().Should().Contain(reason);
    }

    [Fact]
    public void ATypeWithoutATable_ACompositeKey_AndMissingShares_AreElsql080() {
        const string plain = "public sealed class Plain { public Guid OwnerId { get; set; } }";
        Reason(plain, "Plain", "OwnerProperty = \"OwnerId\"", entityFramework: false)
            .Should().Contain("is not a [SqlRecord] of this project");
        const string composite =
            """
            [SqlRecord("members")]
            public sealed partial record Member([property: SqlKey] Guid GroupId, [property: SqlKey] Guid UserId);
            """;
        Reason(composite, "Member", "OwnerProperty = \"UserId\"").Should().Contain("IdProperty");
        Reason(Contact, "Contact", "Shared = true", shares: false).Should().Contain("Elarion.Authorization.PostgreSql");

        static string Reason(string record, string name, string arguments, bool shares = true, bool entityFramework = true) {
            var (_, diagnostics) = Run(
                record + $"\n[ResourceFilter<{name}>({arguments})]\npublic sealed partial class Access;",
                compile: false, shares: shares, entityFramework: entityFramework);
            return diagnostics.Should().ContainSingle(d => d.Id == "ELSQL080").Which.GetMessage();
        }
    }

    [Fact]
    public void TheRulesOfThePublishedPage_Compile() {
        var (_, diagnostics) = Run(
            """"
            [SqlRecord("contacts")]
            public sealed partial record Contact {
                [SqlKey] public required Guid Id { get; init; }
                public required Guid OwnerId { get; init; }
                public DateTimeOffset? ArchivedAt { get; init; }
            }

            [SqlRecord("notes")]
            public sealed partial record Note([property: SqlKey] Guid Id, Guid ContactId);

            [ResourceFilter<Contact>(
                OwnerProperty = nameof(Contact.OwnerId), BypassRole = "Admin",
                Allow = [nameof(GroupMembers)], Require = [nameof(NotArchived)])]
            public sealed partial class ContactAccess {
                private static SqlStatement GroupMembers(SqlResourceRequest<Contact> request) =>
                    request.Operation == ResourceOperation.Read
                    && request.TryGetUserId<Guid>(out var userId)
                        ? new($"""
                               EXISTS (SELECT 1 FROM contact_groups g JOIN group_members m ON m.group_id = g.group_id
                                       WHERE g.contact_id = {request.Column(Contact.SqlColumns.Id)} AND m.user_id = {userId})
                               """)
                        : SqlRows.None;

                private static SqlStatement NotArchived(SqlResourceRequest<Contact> request) =>
                    new($"{request.Column(Contact.SqlColumns.ArchivedAt)} IS NULL");
            }

            [ResourceFilter<Note>(Allow = [nameof(OfAVisibleContact)])]
            public sealed partial class NoteAccess {
                private static SqlStatement OfAVisibleContact(SqlResourceRequest<Note> request) =>
                    new($"""
                         EXISTS (SELECT 1 FROM contacts
                                 WHERE contacts.id = {request.Column(Note.SqlColumns.ContactId)}
                                   AND {ContactAccess.Allows(request.User, request.Operation)})
                         """);
            }
            """");

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void AFilterOverAnEntity_IsLeftToEfCore() {
        var (generated, diagnostics) = Run(
            """
            public sealed class Plain { public Guid OwnerId { get; set; } }

            [ResourceFilter<Plain>(OwnerProperty = "OwnerId")]
            public sealed partial class PlainAccess;
            """);

        diagnostics.Should().BeEmpty();
        generated.Should().NotContain("PlainAccess");
    }

    [Fact]
    public void ABuildingBlockOverACompositeKey_NeedsNoId() {
        var (generated, diagnostics) = Run(
            """
            [SqlRecord("members")]
            public sealed partial record Member([property: SqlKey] Guid GroupId, [property: SqlKey] Guid UserId);

            [ResourceFilter<Member>(OwnerProperty = "UserId", Register = false)]
            public sealed partial class Own;
            """);

        diagnostics.Should().BeEmpty();
        generated.Should().NotContain("        Id = new(");
    }

    [Fact]
    public void AnIrrelevantEdit_ReusesTheOutputs() {
        GeneratorCacheAssert.ReusesOutputsAfterIrrelevantEdit(new SqlRecordMapperGenerator(),
            Usings + Contact +
            "\n[ResourceFilter<Contact>(OwnerProperty = \"OwnerId\", Shared = true)]\npublic sealed partial class ContactAccess;",
            "SqlResourceFilters");
    }

    private const string Usings =
        """
        using System;
        using Elarion.Abstractions.Authorization;
        using Elarion.Sql;

        namespace App;


        """;

    private static (string Generated, IReadOnlyList<Diagnostic> Diagnostics) Run(
        string source, SchemaSnapshot? snapshot = null, bool compile = true, bool shares = true,
        bool entityFramework = true) {
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => shares || Path.GetFileName(path) != "Elarion.Authorization.PostgreSql.dll")
            .Where(path => entityFramework || Path.GetFileName(path) != "Elarion.EntityFrameworkCore.dll")
            .Select(path => SharedMetadataReferences.FromFile(path));
        var compilation = CSharpCompilation.Create(
            "SqlResourceFilterGeneratorTests",
            [
                CSharpSyntaxTree.ParseText(Usings + source, options),
                CSharpSyntaxTree.ParseText(
                    "[assembly: Elarion.Sql.UseElarionSql(Provider = Elarion.Sql.SqlProvider.Npgsql)]", options)
            ],
            platform,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var driver = CSharpGeneratorDriver.Create(
                [new SqlRecordMapperGenerator().AsSourceGenerator()],
                snapshot is null ? [] : [new InMemoryText("/app/" + SchemaSnapshot.FileName, snapshot.ToJson())], options)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics,
                TestContext.Current.CancellationToken);
        if (compile)
            output.GetDiagnostics(TestContext.Current.CancellationToken)
                // CS1701: Npgsql is built against an earlier System.Data.Common than the test host's.
                .Where(static d => d.Severity >= DiagnosticSeverity.Warning && d.Id != "CS1701").Should().BeEmpty();

        return (string.Join("\n", driver.GetRunResult().GeneratedTrees.Select(static tree => tree.ToString())), diagnostics);
    }

    private sealed class InMemoryText(string path, string text) : AdditionalText {
        public override string Path { get; } = path;

        public override SourceText GetText(CancellationToken cancellationToken = default) {
            return SourceText.From(text);
        }
    }
}
