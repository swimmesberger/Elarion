using System.Collections.Immutable;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>
/// <c>ELMOD028</c> (ADR-0181): code of a module that opens a database connection past the SQL session is warned, so the
/// author learns that its statements take on no module role; an EF Core context the session enlists, code in no module,
/// generated code and a design-time factory are not.
/// </summary>
public sealed class ModuleConnectionAnalyzerTests {
    private const string Usings =
        """
        using System.Data.Common;
        using System.Threading.Tasks;
        using Microsoft.EntityFrameworkCore;
        using Npgsql;

        """;

    private const string Billing =
        """
        namespace App.Billing {
            [Elarion.Abstractions.Modules.AppModule("Billing")]
            public static class BillingModule { }

            public sealed class BillingDbContext(DbContextOptions<BillingDbContext> options) : DbContext(options);
        }

        """;

    [Fact]
    public async Task AConnectionFromTheDataSource_InAModule_IsReported() {
        var diagnostics = await AnalyzeAsync(Usings + Billing +
            """
            namespace App.Billing.Sweeping {
                internal sealed class Sweeper(DbDataSource source, NpgsqlDataSource npgsql) {
                    public async Task SweepAsync() {
                        await using var connection = await source.OpenConnectionAsync();
                        using var opened = source.OpenConnection();
                        using var created = source.CreateConnection();
                        using var command = source.CreateCommand();
                        using var batch = source.CreateBatch();
                        await using var typed = await npgsql.OpenConnectionAsync();
                        await using var typedCommand = npgsql.CreateCommand("SELECT 1");
                    }
                }
            }
            """);

        diagnostics.Should().HaveCount(7).And.OnlyContain(d => d.Id == "ELMOD028");
        diagnostics.Should().OnlyContain(d => d.Severity == DiagnosticSeverity.Warning);
        diagnostics[0].GetMessage().Should().StartWith(
            "Module 'Billing' opens a database connection past the SQL session (DbDataSource.OpenConnectionAsync)");
        diagnostics.Select(d => d.GetMessage()).Should().Contain(m => m.Contains("(NpgsqlDataSource.CreateCommand)"));
    }

    [Fact]
    public async Task ANewNpgsqlConnection_InAModule_IsReported() {
        var diagnostics = await AnalyzeAsync(Usings + Billing +
            """
            namespace App.Billing {
                internal sealed class Exporter {
                    public NpgsqlConnection Open(string connectionString) => new NpgsqlConnection(connectionString);
                }
            }
            """);

        diagnostics.Should().ContainSingle(d => d.Id == "ELMOD028")
            .Which.GetMessage().Should().Contain("(new NpgsqlConnection)");
    }

    [Fact]
    public async Task AContextConstructedOrFromAFactory_InAModule_IsReported_AnInjectedOneIsNot() {
        var diagnostics = await AnalyzeAsync(Usings + Billing +
            """
            namespace App.Billing {
                internal sealed class Reports(
                    BillingDbContext injected,
                    IDbContextFactory<BillingDbContext> factory,
                    DbContextOptions<BillingDbContext> options) {
                    public async Task RunAsync() {
                        _ = injected.Model;
                        using var built = new BillingDbContext(options);
                        using var fromFactory = factory.CreateDbContext();
                        await using var fromFactoryAsync = await factory.CreateDbContextAsync();
                    }
                }
            }
            """);

        diagnostics.Select(d => d.GetMessage()).Should().SatisfyRespectively(
            m => m.Should().Contain("(new BillingDbContext, a context the session does not enlist)"),
            m => m.Should().Contain("(IDbContextFactory.CreateDbContext)"),
            m => m.Should().Contain("(IDbContextFactory.CreateDbContextAsync)"));
    }

    [Fact]
    public async Task CodeInNoModule_ADesignTimeFactory_AndGeneratedCode_AreNotReported() {
        var diagnostics = await AnalyzeAsync(Usings + Billing +
                """
                namespace App.Billing {
                    internal sealed class DesignTimeFactory : Microsoft.EntityFrameworkCore.Design.IDesignTimeDbContextFactory<BillingDbContext> {
                        public BillingDbContext CreateDbContext(string[] args) =>
                            new(new DbContextOptionsBuilder<BillingDbContext>().Options);
                    }
                }

                namespace App.Tools {
                    internal sealed class Maintenance(DbDataSource source) {
                        public DbConnection Open() => source.OpenConnection();
                    }
                }
                """,
            """
            // <auto-generated/>
            namespace App.Billing.Generated {
                internal static class Opener {
                    public static Npgsql.NpgsqlConnection Open(string connectionString) => new(connectionString);
                }
            }
            """);

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task APartAssembly_IsItsModulesCode_AndTheSessionsOwnConnectionIsNotReported() {
        var diagnostics = await AnalyzeAsync(
            """
            [assembly: Elarion.Abstractions.Modules.ModulePart("Billing")]

            namespace Acme.Billing.Excel {
                internal sealed class Import(Npgsql.NpgsqlDataSource source, Elarion.Sql.ISqlSession session) {
                    public async System.Threading.Tasks.Task RunAsync() {
                        var connection = await session.GetConnectionAsync(default);
                        using var command = connection.CreateCommand();
                        await using var own = await source.OpenConnectionAsync();
                    }
                }
            }
            """);

        diagnostics.Should().ContainSingle(d => d.Id == "ELMOD028")
            .Which.GetMessage().Should().StartWith("Module 'Billing' opens");
    }

    [Fact]
    public async Task ASuppressedConnection_IsNotReported() {
        var diagnostics = await AnalyzeAsync(Usings + Billing +
            """
            namespace App.Billing {
                internal sealed class Bulk(DbDataSource source) {
            #pragma warning disable ELMOD028 // The bulk load streams past the request's transaction on purpose.
                    public DbConnection Open() => source.OpenConnection();
            #pragma warning restore ELMOD028
                }
            }
            """);

        diagnostics.Where(d => !d.IsSuppressed).Should().BeEmpty();
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(params string[] sources) {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "ModuleConnectionAnalyzerTests",
            sources.Select((source, index) =>
                CSharpSyntaxTree.ParseText(source, parseOptions, index == 0 ? "Code.cs" : $"Generated{index}.g.cs")),
            CreateMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty();

        var diagnostics = await compilation
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new ModuleConnectionAnalyzer()))
            .GetAnalyzerDiagnosticsAsync();
        return [.. diagnostics.OrderBy(static d => d.Location.SourceSpan.Start)];
    }

    private static IReadOnlyList<MetadataReference> CreateMetadataReferences() {
        var trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        trustedPlatformAssemblies.Should().NotBeNull();

        return trustedPlatformAssemblies!
            .Split(Path.PathSeparator)
            .Select(path => SharedMetadataReferences.FromFile(path))
            .ToArray();
    }
}
