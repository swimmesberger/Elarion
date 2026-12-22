using System.Data;
using System.Xml.Linq;
using AwesomeAssertions;
using Elarion.EntityFrameworkCore.BulkOperations;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Elarion.Tests.BulkOperations;

/// <summary>
/// Spec 0090, FR-001 and FR-008: the bulk package stands alone. It references no Elarion project, a context built
/// with <c>UseNpgsql</c> alone can use it, and a context on another provider is refused by name before anything is
/// sent.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BulkStandaloneTests(BulkOperationsFixture fixture) : IClassFixture<BulkOperationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0090_FR001_AContextWithUseNpgsqlAlone_InsertsWithoutRegistration() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var counters = Enumerable.Range(0, 3)
            .Select(i => new BulkCounter { Id = Guid.CreateVersion7(), Key = $"alone-{Guid.CreateVersion7():N}", Count = i })
            .ToList();
        await using var context = new BulkInsertDbContext(new DbContextOptionsBuilder<BulkInsertDbContext>()
            .UseNpgsql(fixture.ConnectionString)
            .Options);

        (await context.Counters.ExecuteInsertAsync(counters, Ct)).Should().Be(3);
        (await context.Counters.ExecuteUpsertAsync(counters, Ct)).Should().Be(3);
    }

    [Fact]
    public void Spec0090_FR001_ThePackageReferencesNoElarionProjectOrAssembly() {
        typeof(UpsertBuilder<>).Assembly.GetReferencedAssemblies()
            .Select(a => a.Name)
            .Should().NotContain(name => name!.StartsWith("Elarion", StringComparison.Ordinal));

        var project = XDocument.Load(Path.Combine(RepositoryRoot(), "src", "Elarion.EntityFrameworkCore.BulkOperations",
            "Elarion.EntityFrameworkCore.BulkOperations.csproj"));
        project.Descendants("ProjectReference").Should().BeEmpty();
        project.Descendants("PackageReference").Select(r => (string?)r.Attribute("Include"))
            .Should().Equal("Npgsql.EntityFrameworkCore.PostgreSQL");
    }

    [Fact]
    public async Task Spec0090_FR008_AContextOnAnotherDatabase_FailsNamingBothProvidersAndSendsNothing() {
        await using var context = new SqliteCountersContext();
        BulkCounter[] counters = [new() { Id = Guid.CreateVersion7(), Key = "k", Count = 1 }];

        var insert = async () => await context.Counters.ExecuteInsertAsync(counters, Ct);
        var upsert = async () => await context.Counters.ExecuteUpsertAsync(counters, u => u.Match(c => c.Key), Ct);

        const string message = "*Npgsql.EntityFrameworkCore.PostgreSQL*Microsoft.EntityFrameworkCore.Sqlite*";
        await insert.Should().ThrowAsync<InvalidOperationException>().WithMessage(message);
        await upsert.Should().ThrowAsync<InvalidOperationException>().WithMessage(message);
        context.Database.GetDbConnection().State.Should().Be(ConnectionState.Closed);
    }

    private static string RepositoryRoot() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null;
             directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Elarion.slnx")))
                return directory.FullName;

        throw new InvalidOperationException("The repository root (Elarion.slnx) was not found above the test output.");
    }

    private sealed class SqliteCountersContext() : DbContext(
        new DbContextOptionsBuilder<SqliteCountersContext>().UseSqlite("Data Source=:memory:").Options) {
        public DbSet<BulkCounter> Counters => Set<BulkCounter>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) {
            modelBuilder.Entity<BulkCounter>(builder => {
                builder.HasKey(counter => counter.Id);
                builder.HasIndex(counter => counter.Key).IsUnique();
            });
        }
    }
}
