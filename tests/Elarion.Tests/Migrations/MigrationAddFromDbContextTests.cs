using AwesomeAssertions;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Migrations;
using Elarion.Migrations.EntityFrameworkCore;
using Elarion.Sql.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// <c>migration add &lt;name&gt; --from-dbcontext &lt;context&gt;</c> (ADR-0188): the create script of an EF Core
/// context, written from its model without a database, as the first script of a stream, once. The database half (the
/// script migrates a fresh database to the schema <c>EnsureCreated</c> makes, <c>db baseline</c> on one it made) is in
/// <see cref="PostgreSqlSchemaCommandTests"/>.
/// </summary>
public sealed class MigrationAddFromDbContextTests : IDisposable {
    // Never connected to: the script is generated from the model.
    private const string Unreachable = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none";

    private readonly string _contentRoot =
        Path.Combine(Path.GetTempPath(), "elarion_create_script_" + Guid.CreateVersion7().ToString("N"));

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    public void Dispose() {
        try {
            Directory.Delete(_contentRoot, true);
        }
        catch (DirectoryNotFoundException) {
            // Nothing was written.
        }
    }

    [Fact]
    public async Task WritesTheContextsCreateScript_AsAVersionedScriptOfTheApplicationsStream() {
        var (exitCode, output) = await RunAsync(Services(), At(9, 15, 0),
            "migration", "add", "CreateSchema", "--from-dbcontext", nameof(ShopDbContext));

        exitCode.Should().Be(0, output);
        var path = Path.Combine(_contentRoot, "Migrations", "V20261209091500__create_schema.sql");
        var script = await File.ReadAllTextAsync(path, TestToken);
        script.Should().StartWith(
            $"-- CreateSchema: the schema of {typeof(ShopDbContext).FullName}, written by 'migration add --from-dbcontext'.\n\n");
        script.Should().Contain("CREATE TABLE shop_customers").And.Contain("CREATE TABLE shop_orders")
            .And.Contain("CREATE UNIQUE INDEX").And.NotContain("\r\n");
        output.Should().Contain("db baseline 20261209091500").And.Contain($"Wrote {path}:");
        // No snapshot yet: the script is written, and the output says it was not checked against one.
        output.Should().Contain(
            $"No schema snapshot at {Path.Combine(_contentRoot, SchemaSnapshot.FileName)}; the script is not checked against one.");
        // No AddScripts yet: the script is written where the application's scripts go, and the output says what reads it.
        output.Should().Contain("warning: no script source of the application's stream reads")
            .And.Contain("o.AddScripts(typeof(Program).Assembly, \"Elarion.Tests.Migrations.\")");
    }

    [Fact]
    public async Task WritesTheScriptWithoutALine_WhenItCreatesEveryTableTheSnapshotRecordsForTheStream() {
        // The audit trail's table is in a stream of its own: the application's create script does not stand for it.
        await WriteSnapshotAsync(
            Table("shop_customers"), Table("shop_orders"), Table("elarion_audit_log") with { Stream = "Elarion.Auditing" });

        var (exitCode, output) = await RunAsync(Services(), At(9, 15, 0),
            "migration", "add", "create_schema", "--from-dbcontext", nameof(ShopDbContext), "--kind", "B");

        exitCode.Should().Be(0, output);
        File.Exists(Path.Combine(_contentRoot, "Migrations", "B20261209091500__create_schema.sql")).Should().BeTrue();
        output.Should().NotContain("lacks").And.NotContain("not checked");
    }

    [Fact]
    public async Task RefusesAScriptThatLacksTablesTheSnapshotRecordsForTheStream_AndNamesThem() {
        // Tables moved to the SQL tier: the context no longer maps them, the snapshot still records them.
        await WriteSnapshotAsync(Table("shop_customers"), Table("shop_invoices"), Table("shop_orders"),
            Table("shop_order_totals") with { Kind = SchemaTableKind.View });

        var (exitCode, output) = await RunAsync(Services(), At(9, 15, 0),
            "migration", "add", "create_schema", "--from-dbcontext", nameof(ShopDbContext), "--kind", "B");

        exitCode.Should().Be(2, output);
        output.Should().Contain($"The create script of {typeof(ShopDbContext).FullName} lacks 2 of the 4 table(s) and view(s) "
                                + $"the schema snapshot {Path.Combine(_contentRoot, SchemaSnapshot.FileName)} records for the "
                                + "application's stream: public.shop_invoices, public.shop_order_totals (view).")
            .And.Contain("--partial");
        Directory.Exists(Path.Combine(_contentRoot, "Migrations")).Should().BeFalse();
    }

    [Fact]
    public async Task WritesAScriptThatLacksTablesTheSnapshotRecords_WithPartial_AndWarnsWhatItLacks() {
        await WriteSnapshotAsync(Table("shop_customers"), Table("shop_invoices"), Table("shop_orders"));

        var (exitCode, output) = await RunAsync(Services(), At(9, 15, 0),
            "migration", "add", "create_schema", "--from-dbcontext", nameof(ShopDbContext), "--kind", "B", "--partial");

        exitCode.Should().Be(0, output);
        File.Exists(Path.Combine(_contentRoot, "Migrations", "B20261209091500__create_schema.sql")).Should().BeTrue();
        output.Should().Contain("warning: the script lacks 1 of the 3 table(s) and view(s) the schema snapshot ")
            .And.Contain("records for the application's stream: public.shop_invoices. Add their statements");
    }

    [Fact]
    public async Task ATableTheContextMapsButExcludesFromMigrations_IsNotInTheScript_AndSoIsMissing() {
        await WriteSnapshotAsync(Table("shop_customers"), Table("shop_orders"));
        var services = Services();
        services.AddElarionDbContext<ShopWithMovedOrdersDbContext>((options, connection) => options.UseNpgsql(connection));

        var (exitCode, output) = await RunAsync(services, At(9, 15, 0),
            "migration", "add", "create_schema", "--from-dbcontext", nameof(ShopWithMovedOrdersDbContext), "--kind", "B");

        exitCode.Should().Be(2, output);
        output.Should().Contain("lacks 1 of the 2 table(s) and view(s)").And.Contain(": public.shop_orders.");
    }

    [Fact]
    public async Task RefusesToWriteTheCreateScriptAgain() {
        (await RunAsync(Services(), At(9, 15, 0), "migration", "add", "create_schema", "--from-dbcontext",
            typeof(ShopDbContext).FullName!)).ExitCode.Should().Be(0);

        var (exitCode, output) = await RunAsync(Services(), At(9, 16, 0),
            "migration", "add", "create_schema", "--from-dbcontext", nameof(ShopDbContext));

        exitCode.Should().Be(1, output);
        output.Should().Contain("V20261209091500__create_schema.sql exists already");
        Directory.GetFiles(Path.Combine(_contentRoot, "Migrations")).Should().ContainSingle();
    }

    [Fact]
    public async Task RefusesAVersionedCreateScript_OnAStreamWithSteps_AndWritesABaselineScriptThere() {
        var services = Services(withScripts: true);

        var refused = await RunAsync(services, At(9, 15, 0), "migration", "add", "schema", "--from-dbcontext", nameof(ShopDbContext));
        var baseline = await RunAsync(services, At(9, 15, 0),
            "migration", "add", "schema", "--from-dbcontext", nameof(ShopDbContext), "--kind", "B");

        refused.ExitCode.Should().Be(1, refused.Output);
        refused.Output.Should().Contain("has versioned steps already").And.Contain("--kind B");
        baseline.ExitCode.Should().Be(0, baseline.Output);
        // Beside the stream's scripts: the folder its resource-name prefix names below the project's root namespace.
        var path = Path.Combine(_contentRoot, "Migrations", "Scripts", "Streams", "Ordered", "App", "B20261209091500__schema.sql");
        File.Exists(path).Should().BeTrue(baseline.Output);
        baseline.Output.Should().Contain($"Wrote {path}:").And.NotContain("warning");
    }

    [Fact]
    public async Task WritesIntoTheProjectOfAnotherAssembly_ThatTheApplicationsStreamReadsItsScriptsFrom() {
        // A source tree: the host's project, and the project of the assembly AddScripts names, found by its file.
        var host = Directory.CreateDirectory(Path.Combine(_contentRoot, "src", "Shop.Host")).FullName;
        await File.WriteAllTextAsync(Path.Combine(_contentRoot, "Shop.slnx"), "<Solution />", TestToken);
        var data = Directory.CreateDirectory(Path.Combine(_contentRoot, "src", "Shop.Data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(data, "Shop.Data.csproj"),
            $"<Project><PropertyGroup><AssemblyName>{ScriptsAssembly.GetName().Name}</AssemblyName><RootNamespace>Shop.Data</RootNamespace></PropertyGroup></Project>",
            TestToken);

        var (exitCode, output) = await RunInAsync(Services(sources: [(ScriptsAssembly, "Shop.Data.Sql.Schema.")]), At(9, 15, 0),
            host, "Shop.Host", "migration", "add", "create_schema", "--from-dbcontext", nameof(ShopDbContext));

        exitCode.Should().Be(0, output);
        var path = Path.Combine(data, "Sql", "Schema", "V20261209091500__create_schema.sql");
        File.Exists(path).Should().BeTrue(output);
        output.Should().Contain($"Wrote {path}:").And.NotContain("warning");
        Directory.Exists(Path.Combine(host, "Migrations")).Should().BeFalse();
    }

    [Fact]
    public async Task RefusesWithTheOutputToPass_WhenTheProjectOfTheScriptsAssemblyIsNotFound() {
        var host = Directory.CreateDirectory(Path.Combine(_contentRoot, "src", "Shop.Host")).FullName;
        await File.WriteAllTextAsync(Path.Combine(_contentRoot, "Shop.slnx"), "<Solution />", TestToken);

        var (exitCode, output) = await RunInAsync(Services(sources: [(ScriptsAssembly, "Shop.Data.Sql.")]), At(9, 15, 0),
            host, "Shop.Host", "migration", "add", "create_schema", "--from-dbcontext", nameof(ShopDbContext));

        exitCode.Should().Be(2, output);
        output.Should().Contain($"{ScriptsAssembly.GetName().Name}.csproj").And.Contain("'Shop.Data.Sql.'")
            .And.Contain("Pass --output");
        Directory.EnumerateFiles(_contentRoot, "*.sql", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task WarnsWhenTheOutputIsAFolderTheStreamDoesNotRead() {
        var elsewhere = Path.Combine(_contentRoot, "Elsewhere");

        var (exitCode, output) = await RunAsync(Services(withScripts: true), At(9, 15, 0),
            "migration", "add", "schema", "--from-dbcontext", nameof(ShopDbContext), "--kind", "B", "--output", elsewhere);

        exitCode.Should().Be(0, output);
        var path = Path.Combine(elsewhere, "B20261209091500__schema.sql");
        File.Exists(path).Should().BeTrue();
        output.Should().Contain($"Wrote {path}:")
            .And.Contain($"warning: the application's stream does not read {path}")
            .And.Contain("as 'Elarion.Tests.Elsewhere.B20261209091500__schema.sql'")
            .And.Contain($"resources starting with '{MigrationScriptDiscoveryTests.ScriptPrefix}Streams.Ordered.App.'")
            .And.Contain($"Move it to {Path.Combine(_contentRoot, "Migrations", "Scripts", "Streams", "Ordered", "App")}");
    }

    [Fact]
    public async Task WritesIntoTheFolderOfAModuleStream_EmbeddedFromTheApplicationsProject() {
        var services = Services();
        services.AddElarionMigrationStream(new MigrationStream {
            Name = "Shop", Schema = "shop",
            Scopes = [new MigrationStreamScope(typeof(ShopDbContext).Assembly, "Elarion.Tests.Modules.Shop")]
        });

        var (exitCode, output) = await RunAsync(services, At(9, 15, 0),
            "migration", "add", "create_shop", "--from-dbcontext", nameof(ShopDbContext), "--stream", "Shop");

        exitCode.Should().Be(0, output);
        File.Exists(Path.Combine(_contentRoot, "Modules", "Shop", "Migrations", "V20261209091500__create_shop.sql"))
            .Should().BeTrue();
        output.Should().Contain("of stream 'Shop'").And.Contain("db baseline 20261209091500 --stream Shop");
    }

    [Fact]
    public async Task RefusesWhatItCannotDo() {
        var unknown = await RunAsync(Services(), At(9, 15, 0), "migration", "add", "x", "--from-dbcontext", "Nope");
        unknown.ExitCode.Should().Be(2, unknown.Output);
        unknown.Output.Should().Contain(typeof(ShopDbContext).FullName!);
        (await RunAsync(Services(), At(9, 15, 0), "migration", "add", "x", "--from-dbcontext", nameof(ShopDbContext),
            "--kind", "R")).ExitCode.Should().Be(2);
        (await RunAsync(Services(), At(9, 15, 0), "migration", "add", "x", "--from-dbcontext", nameof(ShopDbContext),
            "--stream", "Nope")).ExitCode.Should().Be(2);
        (await RunAsync(Services(), At(9, 15, 0), "migration", "add", "x", "--from-dbcontext")).ExitCode.Should().Be(2);
        // A snapshot named on the command line must exist: a mistyped path would skip the check unnoticed.
        var missing = Path.Combine(_contentRoot, "nope.json");
        var mistyped = await RunAsync(Services(), At(9, 15, 0), "migration", "add", "x", "--from-dbcontext",
            nameof(ShopDbContext), "--snapshot", missing);
        mistyped.ExitCode.Should().Be(2, mistyped.Output);
        mistyped.Output.Should().Contain($"--snapshot names {missing}, which does not exist.");

        var withoutGenerator = Services(generator: false);
        var (exitCode, output) = await RunAsync(withoutGenerator, At(9, 15, 0),
            "migration", "add", "x", "--from-dbcontext", nameof(ShopDbContext));
        exitCode.Should().Be(1, output);
        output.Should().Contain("Elarion.Migrations.EntityFrameworkCore");
        Directory.Exists(_contentRoot).Should().BeFalse();
    }

    /// <summary>A schema snapshot of the application's stream (and the audit trail's) at the content root, with these tables.</summary>
    private async Task WriteSnapshotAsync(params SchemaTable[] tables) {
        var snapshot = new SchemaSnapshot {
            Provider = "postgresql",
            DefaultSchema = "public",
            Streams = [
                new SchemaSnapshotStream { Name = "Elarion.Auditing", HistoryTable = "elarion_audit_schema_history" },
                new SchemaSnapshotStream { HistoryTable = "elarion_schema_history" }
            ],
            Tables = tables
        };
        Directory.CreateDirectory(_contentRoot);
        await File.WriteAllTextAsync(Path.Combine(_contentRoot, SchemaSnapshot.FileName), snapshot.ToJson(), TestToken);
    }

    private static SchemaTable Table(string name, string schema = "public") {
        return new SchemaTable {
            Schema = schema, Name = name, Columns = [new SchemaColumn { Name = "Id", Type = "uuid" }], PrimaryKey = ["Id"]
        };
    }

    /// <summary>An assembly with no embedded script: the script source of another project that holds none yet.</summary>
    private static System.Reflection.Assembly ScriptsAssembly => typeof(MigrationOptions).Assembly;

    private static ServiceCollection Services(bool generator = true, bool withScripts = false,
        IReadOnlyList<(System.Reflection.Assembly Assembly, string Prefix)>? sources = null) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(Unreachable);
        services.AddElarionDbContext<ShopDbContext>((options, connection) => options.UseNpgsql(connection));
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            if (withScripts)
                options.AddScripts(typeof(ShopDbContext).Assembly,
                    MigrationScriptDiscoveryTests.ScriptPrefix + "Streams.Ordered.App.");
            foreach (var (assembly, prefix) in sources ?? [])
                options.AddScripts(assembly, prefix);
        });
        if (generator)
            services.AddEntityFrameworkCreateScripts();
        return services;
    }

    private static FakeTimeProvider At(int hour, int minute, int second) {
        return new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, hour, minute, second, TimeSpan.Zero));
    }

    private Task<(int ExitCode, string Output)> RunAsync(IServiceCollection services, TimeProvider time,
        params string[] args) {
        return RunInAsync(services, time, _contentRoot, typeof(ShopDbContext).Assembly.GetName().Name!, args);
    }

    private static async Task<(int ExitCode, string Output)> RunInAsync(IServiceCollection services, TimeProvider time,
        string contentRoot, string applicationName, params string[] args) {
        var output = new StringWriter();
        var environment = new CommandHostEnvironment { ApplicationName = applicationName, ContentRootPath = contentRoot };
        var exitCode = await ElarionCommands.RunAsync(services, environment, args, output, TestToken, time);
        return (exitCode ?? -1, output.ToString());
    }

    private sealed class CommandHostEnvironment : IHostEnvironment {
        public string EnvironmentName { get; set; } = Environments.Development;

        public required string ApplicationName { get; set; }

        public required string ContentRootPath { get; set; }

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

/// <summary>A small EF Core model with a foreign key, a unique index, an enum and a decimal, for create scripts.</summary>
public sealed class ShopDbContext(DbContextOptions<ShopDbContext> options) : DbContext(options) {
    public DbSet<ShopCustomer> Customers => Set<ShopCustomer>();

    public DbSet<ShopOrder> Orders => Set<ShopOrder>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<ShopCustomer>(customer => {
            customer.ToTable("shop_customers");
            customer.Property(c => c.Name).HasMaxLength(200);
            customer.HasIndex(c => c.Email).IsUnique();
        });
        modelBuilder.Entity<ShopOrder>(order => {
            order.ToTable("shop_orders");
            order.Property(o => o.Total).HasPrecision(18, 2);
            order.Property(o => o.Status).HasConversion<string>().HasMaxLength(20);
            order.HasOne<ShopCustomer>().WithMany().HasForeignKey(o => o.CustomerId);
        });
    }
}

/// <summary>ShopDbContext with its orders created elsewhere: still mapped, excluded from EF Core's migrations.</summary>
public sealed class ShopWithMovedOrdersDbContext(DbContextOptions<ShopWithMovedOrdersDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<ShopCustomer>(customer => customer.ToTable("shop_customers"));
        modelBuilder.Entity<ShopOrder>(order => order.ToTable("shop_orders", t => t.ExcludeFromMigrations()));
    }
}

public sealed class ShopCustomer {
    public Guid Id { get; set; }

    public required string Name { get; set; }

    public string? Email { get; set; }
}

public enum ShopOrderStatus {
    Open,
    Paid
}

public sealed class ShopOrder {
    public Guid Id { get; set; }

    public Guid CustomerId { get; set; }

    public decimal Total { get; set; }

    public ShopOrderStatus Status { get; set; }

    public DateTimeOffset PlacedAt { get; set; }
}
