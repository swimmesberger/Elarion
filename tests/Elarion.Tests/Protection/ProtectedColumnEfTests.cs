using System.Data.Common;
using System.Reflection;
using AwesomeAssertions;
using Elarion.Abstractions.Protection;
using Elarion.EntityFrameworkCore.Generators;
using Elarion.Tests.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.Protection;

/// <summary>
/// Spec 0056, "Keep a credential in an EF Core entity": a <c>[GenerateDbSets]</c> context compiled with the real
/// <see cref="DbContextGenerator"/> maps each <see cref="ProtectedValue"/> property of its discovered entities to text,
/// with no configuration of the application's, and stores the payload.
/// </summary>
public abstract class ProtectedColumnEfTests {
    private const string Plaintext = "sk-live-123";

    private static readonly Lazy<Assembly> Compiled = new(Compile);

    private readonly IColumnProtector _protector = ProtectionTestKeys.Ephemeral();

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract bool IsAvailable { get; }

    protected abstract string SkipReason { get; }

    protected static Type UpstreamType => Compiled.Value.GetType("Sample.Gateway.Upstream")!;

    protected abstract DbContextOptions Options();

    protected DbContext NewContext() {
        return (DbContext)Activator.CreateInstance(Compiled.Value.GetType("Sample.Gateway.GatewayDbContext")!, Options())!;
    }

    private static string Purpose(Guid id) => $"gw.upstreams.secret/{id}";

    private object NewUpstream(Guid id, string? secret = Plaintext) {
        var upstream = Activator.CreateInstance(UpstreamType)!;
        UpstreamType.GetProperty("Id")!.SetValue(upstream, id);
        UpstreamType.GetProperty("Name")!.SetValue(upstream, "upstream");
        UpstreamType.GetProperty("Secret")!.SetValue(upstream, secret is null ? null : _protector.Protect(Purpose(id), secret));
        UpstreamType.GetProperty("Refresh")!.SetValue(upstream, _protector.Protect($"gw.upstreams.refresh/{id}", "refresh"));
        return upstream;
    }

    private static ProtectedValue? SecretOf(object upstream) {
        return (ProtectedValue?)UpstreamType.GetProperty("Secret")!.GetValue(upstream);
    }

    private async Task<object?> FindAsync(Guid id) {
        await using var context = NewContext();
        return await context.FindAsync(UpstreamType, [id], Ct);
    }

    private async Task<string?> RawSecretAsync(Guid id) {
        await using var context = NewContext();
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT secret FROM upstreams WHERE id = @id";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@id";
        parameter.Value = context.Database.IsSqlite() ? id.ToString().ToUpperInvariant() : id;
        command.Parameters.Add(parameter);
        return await command.ExecuteScalarAsync(Ct) as string;
    }

    private async Task<Guid> InsertAsync(string? secret = Plaintext) {
        var id = Guid.CreateVersion7();
        await using var context = NewContext();
        context.Add(NewUpstream(id, secret));
        await context.SaveChangesAsync(Ct);
        return id;
    }

    [Fact]
    public void TheModel_MapsAProtectedValueProperty_ToText_WithoutConfiguration() {
        Assert.SkipUnless(IsAvailable, SkipReason);
        using var context = NewContext();

        var entity = context.Model.FindEntityType(UpstreamType)!;
        foreach (var name in new[] { "Secret", "Refresh", "Inherited" }) {
            var property = entity.FindProperty(name);
            property.Should().NotBeNull($"{name} is a protected column");
            property!.GetValueConverter().Should().BeOfType<Elarion.EntityFrameworkCore.ProtectedValueConverter>();
            property.GetValueConverter()!.ProviderClrType.Should().Be<string>();
        }

        context.Model.FindEntityType(typeof(ProtectedValue)).Should().BeNull("a protected value is no entity");
        entity.FindProperty("Secret")!.IsNullable.Should().BeTrue();
    }

    [Fact]
    public async Task SaveAndFind_RoundTripsTheProtectedValue() {
        Assert.SkipUnless(IsAvailable, SkipReason);
        var id = await InsertAsync();

        var found = await FindAsync(id);

        _protector.Unprotect(Purpose(id), SecretOf(found!)!).Plaintext.Should().Be(Plaintext);
    }

    [Fact]
    public async Task TheColumn_HoldsThePayload_NeverThePlaintext() {
        Assert.SkipUnless(IsAvailable, SkipReason);
        var first = await InsertAsync();
        var second = await InsertAsync();

        var raw = await RawSecretAsync(first);

        raw.Should().NotBeNull().And.NotContain(Plaintext);
        ProtectedValue.IsStoredForm(raw).Should().BeTrue();
        raw.Should().NotBe(await RawSecretAsync(second), "two protections of one plaintext differ");
    }

    [Fact]
    public async Task AssigningANewValue_UpdatesTheColumn_AndNothingElseDoesNot() {
        Assert.SkipUnless(IsAvailable, SkipReason);
        var id = await InsertAsync();

        await using (var unchanged = NewContext()) {
            var tracked = await unchanged.FindAsync(UpstreamType, [id], Ct);
            unchanged.Entry(tracked!).State.Should().Be(EntityState.Unchanged);
            unchanged.ChangeTracker.DetectChanges();
            unchanged.ChangeTracker.HasChanges().Should().BeFalse();
        }

        await using (var changed = NewContext()) {
            var tracked = await changed.FindAsync(UpstreamType, [id], Ct);
            UpstreamType.GetProperty("Secret")!.SetValue(tracked, _protector.Protect(Purpose(id), "sk-live-456"));
            (await changed.SaveChangesAsync(Ct)).Should().Be(1);
        }

        _protector.Unprotect(Purpose(id), SecretOf((await FindAsync(id))!)!).Plaintext.Should().Be("sk-live-456");
    }

    [Fact]
    public async Task ANullProtectedValue_IsStoredAsNull() {
        Assert.SkipUnless(IsAvailable, SkipReason);
        var id = await InsertAsync(secret: null);

        SecretOf((await FindAsync(id))!).Should().BeNull();
        (await RawSecretAsync(id)).Should().BeNull();
    }

    private static Assembly Compile() {
        const string source =
            """
            using Elarion.Abstractions.Protection;
            using Microsoft.EntityFrameworkCore;

            namespace Sample.Gateway {
                public abstract class Credentialed {
                    public ProtectedValue? Inherited { get; set; }
                }

                public sealed class Upstream : Credentialed {
                    public System.Guid Id { get; set; }
                    public string Name { get; set; } = "";
                    public ProtectedValue? Secret { get; set; }
                    public ProtectedValue Refresh { get; set; } = null!;
                }

                [Elarion.EntityFrameworkCore.GenerateDbSets]
                public sealed partial class GatewayDbContext : DbContext {
                    public GatewayDbContext(DbContextOptions options) : base(options) {
                    }

                    protected override void OnModelCreating(ModelBuilder modelBuilder) => ConfigureElarion(modelBuilder);
                }

                [Elarion.EntityFrameworkCore.EntityConfiguration]
                public sealed class UpstreamConfiguration : IEntityTypeConfiguration<Upstream> {
                    public void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<Upstream> builder) {
                        builder.ToTable("upstreams");
                        builder.Property(x => x.Id).HasColumnName("id");
                        builder.Property(x => x.Name).HasColumnName("name");
                        builder.Property(x => x.Secret).HasColumnName("secret");
                    }
                }
            }
            """;

        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "ProtectedColumnEfTests.Dynamic",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Select(path => SharedMetadataReferences.FromFile(path))
                .ToArray(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        CSharpGeneratorDriver.Create(new DbContextGenerator())
            .WithUpdatedParseOptions(parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        using var image = new MemoryStream();
        var emitted = output.Emit(image);
        emitted.Success.Should().BeTrue(
            string.Join("\n", emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return Assembly.Load(image.ToArray());
    }
}

/// <summary>The EF-tier scenarios on SQLite (in-process, a database file per test class instance).</summary>
public sealed class SqliteProtectedColumnEfTests : ProtectedColumnEfTests, IAsyncLifetime {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_protected_ef_" + Guid.CreateVersion7().ToString("N") + ".db");

    protected override bool IsAvailable => true;

    protected override string SkipReason => "";

    protected override DbContextOptions Options() {
        return new DbContextOptionsBuilder()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString)
            .Options;
    }

    public async ValueTask InitializeAsync() {
        await using var context = NewContext();
        await context.Database.EnsureCreatedAsync(Ct);
    }

    public ValueTask DisposeAsync() {
        if (File.Exists(_path)) File.Delete(_path);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Docker-gated PostgreSQL for the EF-tier scenarios; the schema is created from the generated model.</summary>
public sealed class PostgreSqlProtectedColumnEfFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public string ConnectionString => _container?.GetConnectionString() ?? throw new InvalidOperationException("Fixture unavailable.");

    public async ValueTask InitializeAsync() {
        try {
            _container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
            IsAvailable = true;
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() {
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }
}

/// <summary>The EF-tier scenarios on PostgreSQL.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlProtectedColumnEfTests(PostgreSqlProtectedColumnEfFixture fixture)
    : ProtectedColumnEfTests, IClassFixture<PostgreSqlProtectedColumnEfFixture>, IAsyncLifetime {
    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    protected override DbContextOptions Options() {
        return new DbContextOptionsBuilder().UseNpgsql(fixture.ConnectionString).Options;
    }

    public async ValueTask InitializeAsync() {
        if (!fixture.IsAvailable) return;

        await using var context = NewContext();
        await context.Database.EnsureCreatedAsync(Ct);
    }

    public ValueTask DisposeAsync() {
        return ValueTask.CompletedTask;
    }
}
