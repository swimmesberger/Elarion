using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Elarion.Tests.Analyzers;

/// <summary>
/// <c>[WrittenBy]</c> (ADR-0107, spec 0067): a shared entity is read by every module and written by the one it names.
/// </summary>
public sealed class EntityWriterAnalyzerTests {
    private const string Usings =
        """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading.Tasks;
        using App.Domain;
        using Elarion.Abstractions.Modules;
        using Elarion.EntityFrameworkCore.BulkOperations;
        using Elarion.Sql;
        using Microsoft.EntityFrameworkCore;

        """;

    private const string Kernel =
        """
        namespace App.Domain {
            [WrittenBy("Companies")]
            public class BankAccount {
                public int Id { get; set; }
                public string? Iban { get; set; }
                public int Uses;
                public void Rename(string iban) { Iban = iban; }
                public static BankAccount Open(string iban) => new() { Iban = iban };
            }
            public sealed class ForeignBankAccount : BankAccount { public string? Bic { get; set; } }
            [WrittenBy("Companies")]
            public sealed class Company {
                public string? Name { get; set; }
                public List<BankAccount> Accounts { get; } = [];
                public void AddAccount(string iban) => Accounts.Add(new BankAccount { Iban = iban });
            }
            [WrittenBy("Companies")]
            public sealed record Rate(int Id, decimal Value);
            // The shape of what the SQL mapper generates for a record.
            public static class RateSql {
                public static Task<bool> UpdateAsync(this ISqlStatementSession session, Rate row) => Task.FromResult(true);
                public static Task<int> UpsertManyAsync(this ISqlStatementSession session, IEnumerable<Rate> rows) => Task.FromResult(1);
                public static Task<int> UpsertManyAsync(this ISqlStatementSession session, IAsyncEnumerable<Rate> rows) => Task.FromResult(1);
            }
            // The contracts the SQL mapper generates for a record (ADR-0250).
            [WrittenBy("Companies")]
            public sealed record Level(int Id) : ISqlKeyConflictRecord<Level>, ISqlUpsertableRecord<Level> {
                public static ISqlRowMapper<Level> SqlMapper => throw new NotSupportedException();
                public static SqlStatement Table => throw new NotSupportedException();
                public static SqlStatement Select => throw new NotSupportedException();
                public static System.Collections.Generic.IReadOnlyList<SqlMappedColumn> MappedColumns => [];
                public static string InsertCommandText => "";
                public static string? InsertReturningCommandText => null;
                public static void BindInsertParameters(System.Data.Common.DbCommand command, Level row) { }
                public static string InsertMissingFromSuffix => "";
                public static string UpsertFromSuffix => "";
            }
            public sealed record Movement(int Id) : ISqlRecord<Movement> {
                public static ISqlRowMapper<Movement> SqlMapper => throw new NotSupportedException();
                public static SqlStatement Table => throw new NotSupportedException();
                public static SqlStatement Select => throw new NotSupportedException();
                public static System.Collections.Generic.IReadOnlyList<SqlMappedColumn> MappedColumns => [];
                public static string InsertCommandText => "";
                public static string? InsertReturningCommandText => null;
                public static void BindInsertParameters(System.Data.Common.DbCommand command, Movement row) { }
            }
            public sealed class Statement { public BankAccount? Account { get; set; } public int AccountId { get; set; } }
            public sealed class AppDb(DbContextOptions<AppDb> options) : DbContext(options) {
                public DbSet<BankAccount> Accounts => Set<BankAccount>();
                public DbSet<Statement> Statements => Set<Statement>();
                protected override void OnModelCreating(ModelBuilder builder) =>
                    builder.Entity<BankAccount>().HasData(new BankAccount { Id = 1 });
            }
            public sealed class BankAccountConfiguration : IEntityTypeConfiguration<BankAccount> {
                public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<BankAccount> builder) =>
                    builder.HasData(new BankAccount { Id = 2 });
            }
        }
        namespace App.Companies { [AppModule("Companies")] public static class CompaniesModule; }
        namespace App.Banking { [AppModule("Banking")] public static class BankingModule; }

        """;

    [Theory]
    [InlineData("account.Iban = \"x\";", "sets BankAccount.Iban")]
    [InlineData("account.Uses += 1;", "sets BankAccount.Uses")]
    [InlineData("account.Uses++;", "sets BankAccount.Uses")]
    [InlineData("account.Iban ??= \"x\";", "sets BankAccount.Iban")]
    [InlineData("(account.Iban, var other) = (\"x\", 1);", "sets BankAccount.Iban")]
    [InlineData("new ForeignBankAccount().ToString();", "new ForeignBankAccount")]
    [InlineData("db.Add(new BankAccount { Iban = \"x\", Id = 3 });", "new BankAccount")]
    [InlineData("_ = new Statement { Account = { Iban = \"x\" } };", "sets BankAccount.Iban")]
    [InlineData("_ = rate with { Value = 2 };", "with")]
    [InlineData("company.Accounts.Add(account);", "Company.Accounts.Add")]
    [InlineData("company.Accounts.Clear();", "Company.Accounts.Clear")]
    [InlineData("db.Accounts.Add(account);", "DbSet.Add")]
    [InlineData("await db.Accounts.AddAsync(account);", "DbSet.AddAsync")]
    [InlineData("db.Accounts.RemoveRange(db.Accounts.Where(a => a.Id > 1));", "DbSet.RemoveRange")]
    [InlineData("db.Accounts.AddRange(accounts);", "DbSet.AddRange")]
    [InlineData("db.Accounts.UpdateRange(account, account);", "DbSet.UpdateRange")]
    [InlineData("db.Remove(account);", "DbContext.Remove")]
    [InlineData("db.Update((object)account);", "DbContext.Update")]
    [InlineData("db.AddRange(statement, account);", "DbContext.AddRange")]
    [InlineData("db.Attach(account);", "DbContext.Attach")]
    [InlineData("db.Entry(account).State = EntityState.Modified;", "sets EntityEntry.State")]
    [InlineData("db.Entry(account).Property(a => a.Iban).CurrentValue = \"x\";", "sets PropertyEntry.CurrentValue")]
    [InlineData("db.Entry(account).CurrentValues.SetValues(new { Iban = \"x\" });", "PropertyValues.SetValues")]
    [InlineData("await db.Accounts.Where(a => a.Id == 1).ExecuteDeleteAsync();", "ExecuteDeleteAsync")]
    [InlineData("await db.Accounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.Iban, \"x\"));", "ExecuteUpdateAsync")]
    [InlineData("await db.Accounts.ExecuteInsertAsync(accounts);", "ExecuteInsertAsync")]
    [InlineData("await db.Accounts.ExecuteUpsertAsync(accounts);", "ExecuteUpsertAsync")]
    [InlineData("await db.Accounts.ExecuteUpsertAsync(accounts, u => u.Match(a => a.Iban).DoNothing());",
        "ExecuteUpsertAsync")]
    [InlineData("await session.UpdateAsync(rate);", "ISqlSession.UpdateAsync")]
    [InlineData("await session.UpsertManyAsync(new[] { rate });", "ISqlSession.UpsertManyAsync")]
    [InlineData("await session.UpsertManyAsync(default(IAsyncEnumerable<Rate>)!);", "ISqlSession.UpsertManyAsync")]
    // Spec 0091, FR-026 and FR-027: the record of an insert from a query is its type argument, a stream's its element.
    [InlineData("await session.InsertFromAsync<Level>($\"SELECT 1 AS id\");", "ISqlSession.InsertFromAsync")]
    [InlineData("await session.InsertMissingFromAsync<Level>($\"SELECT 1 AS id\");", "ISqlSession.InsertMissingFromAsync")]
    [InlineData("await session.UpsertFromAsync<Level>($\"SELECT 1 AS id\");", "ISqlSession.UpsertFromAsync")]
    [InlineData("await session.InsertFromReturningAsync<Level>($\"SELECT 1 AS id\");", "ISqlSession.InsertFromReturningAsync")]
    [InlineData("IAsyncEnumerable<Level> levels = null!; await session.CopyInAsync(levels);", "ISqlSession.CopyInAsync")]
    [InlineData("await session.CopyInAsync([new Level(1)]);", "new Level")]
    public async Task Spec0067_FR002_AWriteInAnotherModule_IsReportedOnce(string statement, string what) {
        var diagnostic = (await AnalyzeAsync(Usings + Kernel + Code("App.Banking.Import", statement)))
            .Should().ContainSingle().Subject;

        diagnostic.Id.Should().Be("ELMOD032");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.GetMessage().Should().StartWith("Module 'Banking' writes '").And.Contain($"({what})")
            .And.Contain("only module 'Companies' writes");

        (await AnalyzeAsync(Usings + Kernel + Code("App.Companies.Accounts", statement))).Should().BeEmpty();
    }

    // Spec 0091, FR-028: the query is SQL text, and reading another module's table is allowed.
    [Fact]
    public async Task Spec0091_FR028_AnInsertFromAQueryOverAnotherModulesTable_IntoTheModulesOwn_IsNotReported() {
        (await AnalyzeAsync(Usings + Kernel + Code("App.Banking.Import",
            "await session.InsertFromAsync<Movement>($\"SELECT id FROM levels\"); "
            + "await foreach (var level in session.QueryBatchesAsync<Level>($\"SELECT id FROM levels\")) { }"))).Should().BeEmpty();
    }

    // Spec 0091, FR-026: written from no module.
    [Fact]
    public async Task Spec0091_FR026_AnInsertFromAQueryInNoModule_IsReported() {
        (await AnalyzeAsync(Usings + Kernel + Code("App.Tools", "await session.UpsertFromAsync<Level>($\"SELECT 1 AS id\");")))
            .Should().ContainSingle().Which.Id.Should().Be("ELMOD033");
    }

    // The read-back verbs of the bulk package (spec 0090, FR-032), with and without a configuration.
    [Theory]
    [InlineData("await db.Accounts.ExecuteInsertReadBackAsync(accounts);", "ExecuteInsertReadBackAsync")]
    [InlineData("await db.Accounts.ExecuteUpsertReadBackAsync(accounts);", "ExecuteUpsertReadBackAsync")]
    [InlineData("await db.Accounts.ExecuteUpsertReadBackAsync(accounts, u => u.Match(a => a.Iban).DoNothing());",
        "ExecuteUpsertReadBackAsync")]
    public async Task Spec0090_FR032_TheReadBackVerbs_AreWrites(string statement, string what) {
        var diagnostics = await AnalyzeAsync(Usings + Kernel + Code("App.Banking.Import", statement));

        diagnostics.Should().ContainSingle().Which.GetMessage().Should().Contain($"({what})");
        (await AnalyzeAsync(Usings + Kernel + Code("App.Companies.Accounts", statement))).Should().BeEmpty();
    }

    [Theory]
    [InlineData("_ = await db.Accounts.AsNoTracking().Where(a => a.Iban == \"x\").ToListAsync();")]
    [InlineData("_ = db.Accounts.Join(db.Statements, a => a.Id, s => s.AccountId, (a, s) => a.Iban).ToList();")]
    [InlineData("_ = db.Accounts.Select(a => new BankAccount { Id = a.Id }).ToList();")]
    [InlineData("statement.Account = account; db.Statements.Add(statement);")]
    [InlineData("var found = new List<BankAccount>(); found.Add(account); found.Clear();")]
    [InlineData("await db.Statements.ExecuteDeleteAsync();")]
    [InlineData("var local = account.Iban; local = \"x\";")]
    // Limits the ADR records: a method of the entity, and SQL text.
    [InlineData("account.Rename(\"x\"); company.AddAccount(\"x\"); _ = BankAccount.Open(\"x\");")]
    [InlineData("await db.Database.ExecuteSqlAsync($\"DELETE FROM accounts\");")]
    public async Task Spec0067_FR003_ReadingIsFree_AndWhatTheCheckCannotSeeIsNotReported(string statement) {
        (await AnalyzeAsync(Usings + Kernel + Code("App.Banking.Import", statement))).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0067_FR004_AStaticHelperUnderNoModule_IsReported() {
        var diagnostics = await AnalyzeAsync(Usings + Kernel +
            """
            namespace App.Support {
                public static class AccountUpserts {
                    public static void Upsert(AppDb db, BankAccount account, string iban) {
                        account.Iban = iban;
                        db.Accounts.Update(account);
                    }
                }
            }
            """);

        diagnostics.Select(static d => d.Id).Should().Equal("ELMOD033", "ELMOD033");
        diagnostics[0].GetMessage().Should().Contain("move 'AccountUpserts' into module 'Companies'");
        (await AnalyzeAsync(Usings + Kernel)).Should().BeEmpty(
            "the entity's own methods, the context and the entity configuration are not the helper");
        (await AnalyzeAsync(Usings + Kernel + Code("App.Support", "account.Iban = \"x\";"), testProject: true))
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("namespace App.Banking { [WrittenBy(\"Banking\")] public class Own; }", "internal to module 'Banking'")]
    [InlineData("namespace App.Banking { [ModuleContract, WrittenBy(\"Companies\")] public class Own; }",
        "module 'Banking' publishes the type")]
    [InlineData("namespace App.Domain { [WrittenBy(\"Company\")] public class Typo; }", "has no module of that name, only")]
    [InlineData("namespace App.Domain { [WrittenBy(\"Companies\")] public static class Helper; }", "holds no rows")]
    [InlineData("namespace App.Banking { [ModuleContract, WrittenBy(\"Banking\")] public class Own; }", null)]
    public async Task Spec0067_FR005_AnAttributeThatNamesNoWriter_IsReported(string source, string? expected) {
        var diagnostics = await AnalyzeAsync(Usings + Kernel + source);

        if (expected is null) diagnostics.Should().BeEmpty();
        else
            diagnostics.Should().ContainSingle(static d => d.Id == "ELMOD034").Which.GetMessage().Should()
                .Contain(expected);
    }

    [Fact]
    public async Task Spec0067_FR001_TheEntityAndItsWriterMayLiveInOtherAssemblies() {
        var domain = Compile("Domain", Usings.Replace("using App.Domain;", "") +
                                       "namespace App.Domain { [WrittenBy(\"Companies\")] public class Plant { public int Id; } }");
        (await DiagnosticsOf(domain)).Should().BeEmpty("a kernel assembly does not see the modules above it");

        const string write = "public static class Seeds { public static void Run(Plant plant) => plant.Id = 1; }";
        var part = Compile("Banking.Excel",
            "using App.Domain; [assembly: Elarion.Abstractions.Modules.ModulePart(\"Banking\")] " + write, domain);
        (await DiagnosticsOf(part)).Should().ContainSingle(static d => d.Id == "ELMOD032");
        var writer = Compile("Companies.Excel",
            "using App.Domain; [assembly: Elarion.Abstractions.Modules.ModulePart(\"Companies\")] " + write, domain);
        (await DiagnosticsOf(writer)).Should().BeEmpty();
        (await DiagnosticsOf(Compile("Support", "using App.Domain; " + write, domain)))
            .Should().ContainSingle(static d => d.Id == "ELMOD033");
    }

    private static string Code(string ns, string statement) =>
        $$"""
          namespace {{ns}} {
              internal sealed class Run(AppDb db, ISqlSession session) {
                  public async Task RunAsync(BankAccount account, List<BankAccount> accounts, Company company, Rate rate,
                      Statement statement) {
                      await Task.Yield();
                      {{statement}}
                  }
              }
          }
          """;

    private static Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, bool testProject = false) =>
        DiagnosticsOf(Compile("EntityWriterAnalyzerTests", source), testProject);

    private static CSharpCompilation Compile(string name, string source, CSharpCompilation? reference = null) {
        var ct = TestContext.Current.CancellationToken;
        var compilation = CSharpCompilation.Create(name,
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: ct)],
            [
                .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(static path => SharedMetadataReferences.FromFile(path)),
                .. reference is null ? [] : new[] { (MetadataReference)reference.ToMetadataReference() }
            ],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
        compilation.GetDiagnostics(ct).Where(static d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return compilation;
    }

    private static async Task<ImmutableArray<Diagnostic>> DiagnosticsOf(Compilation compilation,
        bool testProject = false) {
        var options = new AnalyzerOptions([], new Options(testProject));
        var diagnostics = await compilation.WithAnalyzers([new EntityWriterAnalyzer()], options)
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
        return [.. diagnostics.OrderBy(static d => d.Location.SourceSpan.Start)];
    }

    private sealed class Options(bool testProject) : AnalyzerConfigOptionsProvider {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Values(testProject);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;

        private sealed class Values(bool testProject) : AnalyzerConfigOptions {
            public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) {
                value = testProject && key == "build_property.IsTestProject" ? "true" : null;
                return value is not null;
            }
        }
    }
}
