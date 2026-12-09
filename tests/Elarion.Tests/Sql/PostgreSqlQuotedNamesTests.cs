using System.Reflection;
using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.Generators;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>Docker-gated PostgreSQL fixture for ADR-0185: the quoted tables, one of them in a quoted schema.</summary>
public sealed class PostgreSqlQuotedNamesFixture : IAsyncLifetime {
    /// <summary>The tables only PostgreSQL gets: a quoted schema, and a table read by records from the snapshot.</summary>
    internal const string PostgreSqlSchema =
        """
        CREATE SCHEMA "Billing";
        CREATE TABLE "Billing"."QuotedInvoices" (
            "Id" bigint PRIMARY KEY,
            "Total" numeric NOT NULL
        );

        CREATE TABLE "QuotedProfiles" (
            "Id" uuid PRIMARY KEY,
            "DisplayName" text NOT NULL,
            "Email" text NULL,
            created_at timestamptz NOT NULL
        );
        """;

    private PostgreSqlContainer? _container;
    private NpgsqlDataSource? _dataSource;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public string ConnectionString => _container?.GetConnectionString() ?? throw new InvalidOperationException("Fixture unavailable.");

    public NpgsqlDataSource DataSource => _dataSource ?? throw new InvalidOperationException("Fixture unavailable.");

    public async ValueTask InitializeAsync() {
        try {
            var container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
            _container = container;
            _dataSource = NpgsqlDataSource.Create(container.GetConnectionString());
            await using var command = _dataSource.CreateCommand(SqlQuotedNamesTests.Schema + PostgreSqlSchema);
            await command.ExecuteNonQueryAsync();
            IsAvailable = true;
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }
}

/// <summary>
/// ADR-0185 on PostgreSQL: the shared scenarios (the writes of many rows as one statement over arrays, the copy as
/// binary COPY), a quoted schema, and the records whose columns come from a snapshot of the quoted tables.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlQuotedNamesTests(PostgreSqlQuotedNamesFixture fixture)
    : SqlQuotedNamesTests, IClassFixture<PostgreSqlQuotedNamesFixture> {
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource));
    }

    [Fact]
    public async Task ATableInAQuotedSchema_IsWrittenAndReadByKey() {
        SkipUnlessAvailable();
        var invoice = new QuotedInvoice { Id = Random.Shared.NextInt64(1, long.MaxValue), Total = 12.5m };
        await using var session = NewSession();

        QuotedInvoice.Table.ToString().Should().Be("\"Billing\".\"QuotedInvoices\"");
        await session.InsertAsync(invoice, Ct);
        (await session.FindAsync(QuotedInvoice.ByKey(invoice.Id), Ct)).Should().Be(invoice);
        (await session.UpsertAsync(invoice with { Total = 13m }, Ct)).Total.Should().Be(13m);
        (await session.DeleteAsync(QuotedInvoice.ByKey(invoice.Id), Ct)).Should().BeTrue();
    }

    [Fact]
    public async Task RecordsFromTheSnapshotOfQuotedTables_ReadAndWriteThem() {
        // A FromSchema record with declared properties (one matched by snake_case), and a FromStatement record over a
        // quoted table: the snapshot is the database's own description, as db snapshot writes it.
        SkipUnlessAvailable();
        const string source =
            """"
            #nullable enable
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Sql;

            namespace Sample.Quoted;

            [SqlRecord("QuotedProfiles", FromSchema = true)]
            public sealed partial record Profile {
                public required string DisplayName { get; init; }

                public required DateTimeOffset CreatedAt { get; init; }
            }

            [SqlRecord(FromStatement = nameof(Query))]
            public sealed partial record MemberRole {
                public static SqlStatement Query(Guid workspace) => new(
                    $"""SELECT "UserId", "Role" FROM "QuotedMembers" WHERE "WorkspaceId" = {workspace} ORDER BY "Rank" """);
            }

            public static class Scenario {
                public static async Task<string> RunAsync(ISqlSession db, Guid workspace, CancellationToken ct) {
                    var profile = new Profile {
                        Id = Guid.CreateVersion7(), DisplayName = "Ada", Email = null,
                        CreatedAt = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero)
                    };
                    await db.InsertAsync(profile, ct);
                    var found = await db.FindAsync(Profile.ByKey(profile.Id), ct);
                    var roles = await db.QueryAsync<MemberRole>(MemberRole.Query(workspace), ct);
                    return found!.DisplayName + "@" + found.CreatedAt.ToString("yyyy-MM-dd HH:mm") + ";"
                           + string.Join(",", roles.Select(r => r.UserId + ":" + r.Role));
                }
            }
            """";
        var workspace = Guid.CreateVersion7();
        await using (var session = NewSession())
            await session.InsertManyAsync([
                new QuotedMember { Id = Guid.CreateVersion7(), WorkspaceId = workspace, UserId = "u-b", Role = "admin", Rank = 2 },
                new QuotedMember { Id = Guid.CreateVersion7(), WorkspaceId = workspace, UserId = "u-a", Role = "member", Rank = 1 }
            ], cancellationToken: Ct);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(fixture.ConnectionString);
        await using var provider = services.BuildServiceProvider();
        var tools = provider.GetRequiredService<IMigrationDatabaseTools>();
        var described = await tools.DescribeAsync(new SchemaDescribeOptions(), Ct);
        var statements = await tools.DescribeStatementsAsync(RegisteredStatements(source, described), Ct);
        var snapshot = described with { Statements = statements };

        var scenario = Compile(source, snapshot).GetType("Sample.Quoted.Scenario")!;
        var run = (Task<string>)scenario.GetMethod("RunAsync")!.Invoke(null, [NewSession(), workspace, Ct])!;

        (await run).Should().Be("Ada@2026-12-01 08:00;u-a:member,u-b:admin");
    }

    private static IReadOnlyList<string> RegisteredStatements(string source, SchemaSnapshot snapshot) {
        var result = Driver(snapshot with { Statements = [] }).RunGenerators(Compilation(source), Ct).GetRunResult();
        var catalog = result.GeneratedTrees.Single(tree => tree.FilePath.EndsWith("ElarionSqlStatements.g.cs", StringComparison.Ordinal));
        return [
            .. catalog.GetRoot(Ct).DescendantNodes().OfType<LiteralExpressionSyntax>()
                .Where(literal => literal.IsKind(SyntaxKind.StringLiteralExpression))
                .Select(literal => literal.Token.ValueText)
        ];
    }

    private static Assembly Compile(string source, SchemaSnapshot snapshot) {
        Driver(snapshot).RunGeneratorsAndUpdateCompilation(Compilation(source), out var output, out var diagnostics, Ct);
        diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Should().BeEmpty();
        using var stream = new MemoryStream();
        var emit = output.Emit(stream, cancellationToken: Ct);
        emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return Assembly.Load(stream.ToArray());
    }

    private static GeneratorDriver Driver(SchemaSnapshot snapshot) {
        return CSharpGeneratorDriver.Create([new SqlRecordMapperGenerator().AsSourceGenerator()],
            [new InMemoryText("/app/" + SchemaSnapshot.FileName, snapshot.ToJson())], ParseOptions);
    }

    private static CSharpCompilation Compilation(string source) {
        var trustedPlatformAssemblies = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        return CSharpCompilation.Create(
            "Elarion.Tests.QuotedNames.Sample" + Guid.CreateVersion7().ToString("N"),
            [CSharpSyntaxTree.ParseText(source, ParseOptions, cancellationToken: Ct)],
            [
                .. trustedPlatformAssemblies.Split(Path.PathSeparator).Select(path => SharedMetadataReferences.FromFile(path)),
                SharedMetadataReferences.FromFile(typeof(SqlRecordAttribute).Assembly.Location),
                SharedMetadataReferences.FromFile(typeof(Elarion.Paging.SortKeySet).Assembly.Location),
                SharedMetadataReferences.FromFile(typeof(Elarion.Abstractions.AppError).Assembly.Location)
            ],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private sealed class InMemoryText(string path, string text) : AdditionalText {
        public override string Path => path;

        public override SourceText GetText(CancellationToken cancellationToken = default) {
            return SourceText.From(text);
        }
    }
}
