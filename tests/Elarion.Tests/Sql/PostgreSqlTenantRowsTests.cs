using System.Reflection;
using AwesomeAssertions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.Generators;
using Elarion.Tests.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>Docker-gated PostgreSQL fixture for spec 0042: creates the tables of the tenant-scoped records once.</summary>
public sealed class PostgreSqlTenantRowsFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;
    private NpgsqlDataSource? _dataSource;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public NpgsqlDataSource DataSource => _dataSource ?? throw new InvalidOperationException("Fixture unavailable.");

    public string ConnectionString =>
        _container?.GetConnectionString() ?? throw new InvalidOperationException("Fixture unavailable.");

    public async ValueTask InitializeAsync() {
        try {
            var container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
            _container = container;
            _dataSource = NpgsqlDataSource.Create(container.GetConnectionString());
            await using var command = _dataSource.CreateCommand(SqlTenantRowsTests.Schema);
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
/// Spec 0042 on PostgreSQL: the shared scenarios, and the statements only PostgreSQL sends: COPY and the many-row update
/// over arrays.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlTenantRowsTests(PostgreSqlTenantRowsFixture fixture)
    : SqlTenantRowsTests, IClassFixture<PostgreSqlTenantRowsFixture> {
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    private protected override SqlSession NewSession(ITenantContext? tenant) {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource), tenant: tenant);
    }

    [Fact]
    public async Task CopyIn_StampsTheTenant_AndRefusesARowOfAnother() {
        SkipUnlessAvailable();
        var rows = Enumerable.Range(0, 3)
            .Select(i => new TenantProject { Id = Guid.CreateVersion7(), Name = "copy" + i })
            .ToArray();
        await using (var a = As(TenantA)) (await a.CopyInAsync(rows, Ct)).Should().Be(3);

        await using (var check = As(TenantA))
            (await check.FindManyAsync(TenantProject.ByKeys(rows.Select(static r => r.Id)), Ct))
                .Should().HaveCount(3).And.OnlyContain(r => r.TenantId == Guid.Parse(TenantA));

        var foreign = new TenantProject { Id = Guid.CreateVersion7(), Name = "foreign", TenantId = Guid.Parse(TenantB) };
        await using var b = As(TenantA);
        var copy = async () => await b.CopyInAsync([foreign], Ct);
        await copy.Should().ThrowAsync<TenantScopeViolationException>();
    }

    [Fact]
    public async Task UpdateMany_ChangesOnlyTheTenantsRows_AndRefusesARowOfAnother() {
        SkipUnlessAvailable();
        TenantProject project;
        TenantTask[] tasks;
        await using (var a = As(TenantA)) {
            project = await a.InsertAsync(new TenantProject { Id = Guid.CreateVersion7(), Name = "many" }, Ct);
            tasks = [
                await a.InsertAsync(new TenantTask { Id = Guid.CreateVersion7(), ProjectId = project.Id, Title = "1" }, Ct),
                await a.InsertAsync(new TenantTask { Id = Guid.CreateVersion7(), ProjectId = project.Id, Title = "2" }, Ct)
            ];
            var updated = await a.UpdateManyAsync(tasks.Select(static t => t with { Title = t.Title + "!" }), Ct);
            updated.IsSuccess.Should().BeTrue();
            updated.Value!.Select(static t => t.Title).Should().BeEquivalentTo("1!", "2!");
        }

        await using var b = As(TenantB);
        var foreign = async () => await b.UpdateManyAsync(tasks.Select(static t => t with { Title = "b" }), Ct);
        await foreign.Should().ThrowAsync<TenantScopeViolationException>();
        // A's keys under B's tenant: the predicate matches none of them.
        var asB = await b.UpdateManyAsync(
            tasks.Select(t => t with { Title = "b", TenantId = Guid.Parse(TenantB), Version = t.Version + 1 }), Ct);
        asB.IsSuccess.Should().BeFalse();
    }

    [Fact]
    public async Task ARecordFromTheSchema_IsInsertedWithoutItsTenant_AndTheInsertStampsIt() {
        // The tenant column of a record from the schema is generated without 'required' (spec 0042, FR-001): a new row
        // compiles without it, and the insert stamps the current tenant.
        SkipUnlessAvailable();
        const string source =
            """
            #nullable enable
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Elarion.Sql;

            namespace Sample.TenantSchema;

            [SqlRecord("tenant_projects", FromSchema = true)]
            [SqlTenantScoped]
            public sealed partial record SchemaProject;

            public static class Scenario {
                public static async Task<string> RunAsync(ISqlSession db, CancellationToken ct) {
                    var stored = await db.InsertAsync(new SchemaProject { Id = Guid.CreateVersion7(), Name = "from the schema" }, ct);
                    var found = await db.FindAsync(SchemaProject.ByKey(stored.Id), ct);
                    return stored.TenantId + "|" + found!.TenantId;
                }
            }
            """;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(fixture.ConnectionString);
        await using var provider = services.BuildServiceProvider();
        var described = await provider.GetRequiredService<IMigrationDatabaseTools>()
            .DescribeAsync(new SchemaDescribeOptions(), Ct);

        var scenario = Compile(source, described with { Statements = [] }).GetType("Sample.TenantSchema.Scenario")!;
        await using var a = As(TenantA);
        var run = (Task<string>)scenario.GetMethod("RunAsync")!.Invoke(null, [a, Ct])!;

        (await run).Should().Be(TenantA + "|" + TenantA);
    }

    private static Assembly Compile(string source, SchemaSnapshot snapshot) {
        var compilation = CSharpCompilation.Create(
            "Elarion.Tests.TenantSchema.Sample" + Guid.CreateVersion7().ToString("N"),
            [CSharpSyntaxTree.ParseText(source, ParseOptions, cancellationToken: Ct)],
            [
                .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(path => SharedMetadataReferences.FromFile(path)),
                SharedMetadataReferences.FromFile(typeof(SqlRecordAttribute).Assembly.Location),
                SharedMetadataReferences.FromFile(typeof(Elarion.Paging.SortKeySet).Assembly.Location),
                SharedMetadataReferences.FromFile(typeof(Elarion.Abstractions.AppError).Assembly.Location)
            ],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create([new SqlRecordMapperGenerator().AsSourceGenerator()],
                [new InMemoryText("/app/" + SchemaSnapshot.FileName, snapshot.ToJson())], ParseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, Ct);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        using var stream = new MemoryStream();
        var emit = output.Emit(stream, cancellationToken: Ct);
        emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return Assembly.Load(stream.ToArray());
    }

    private sealed class InMemoryText(string path, string text) : AdditionalText {
        public override string Path => path;

        public override SourceText GetText(CancellationToken cancellationToken = default) {
            return SourceText.From(text);
        }
    }
}
