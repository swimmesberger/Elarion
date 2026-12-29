using AwesomeAssertions;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Migrations;
using Elarion.Migrations.EntityFrameworkCore;
using Elarion.Sql.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// The drift check of an EF Core model (ADR-0192): the tables a context maps, compared with the schema snapshot after some
/// tables moved to the SQL tier. The snapshot is the database's truth; the model is reported where it does not follow.
/// The same check against a real PostgreSQL catalog is in <see cref="PostgreSqlSchemaCommandTests"/>.
/// </summary>
public sealed class EntityFrameworkSchemaDriftTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture>, IDisposable {
    // Never connected to: the model is read from the context.
    private const string Unreachable = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none";

    private readonly string _contentRoot =
        Path.Combine(Path.GetTempPath(), "elarion_model_drift_" + Guid.CreateVersion7().ToString("N"));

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
    public void AContextThatAgreesWithTheSnapshot_HasNoDifferenceAndNoNote() {
        var notes = new List<string>();

        var differences = SchemaDrift.CompareModelWithNotes(ShopSnapshot(),
            EntityFrameworkSchemaDrift.Describe(Shop()), nameof(ShopDbContext), notes);

        differences.Should().BeEmpty();
        notes.Should().BeEmpty();
        EntityFrameworkSchemaDrift.Compare(Shop(), ShopSnapshot()).Should().BeEmpty();
    }

    [Fact]
    public void AColumnAScriptRenamed_IsReportedOnBothSides() {
        var snapshot = ShopSnapshot(orders: columns => [
            .. columns.Where(c => c.Name != "Total"), Column("Amount", "numeric")
        ]);

        Messages(EntityFrameworkSchemaDrift.Compare(Shop(), snapshot)).Should().BeEquivalentTo(
            "column public.shop_orders.\"Total\" of ShopDbContext is missing from the snapshot.",
            "column public.shop_orders.Amount is in the snapshot but not in ShopDbContext.");
    }

    [Fact]
    public void ANullabilityMismatch_IsReported() {
        var snapshot = ShopSnapshot(customers: columns => [
            .. columns.Select(c => c.Name == "Email" ? c with { Nullable = false } : c)
        ]);

        Messages(EntityFrameworkSchemaDrift.Compare(Shop(), snapshot)).Should().Equal(
            "column public.shop_customers.Email is NOT NULL in the snapshot, nullable in ShopDbContext.");
    }

    [Fact]
    public void ATypeMismatch_IsReported_AndATypesModifiersAreNot() {
        // The model says character varying(20) and numeric(18,2); the snapshot's catalog names carry no modifier.
        var snapshot = ShopSnapshot(orders: columns => [
            .. columns.Select(c => c.Name == "Status" ? c with { Type = "int4" } : c)
        ]);

        Messages(EntityFrameworkSchemaDrift.Compare(Shop(), snapshot)).Should().Equal(
            "column public.shop_orders.Status has the type int4 in the snapshot, varchar in ShopDbContext.");
    }

    [Fact]
    public void AKeyTheModelDeclaresAndTheDatabaseLacks_IsReported() {
        var snapshot = ShopSnapshot() with {
            Tables = [.. ShopSnapshot().Tables.Select(t => t.Name == "shop_customers" ? t with { UniqueKeys = [] } : t)]
        };

        Messages(EntityFrameworkSchemaDrift.Compare(Shop(), snapshot)).Should().Equal(
            "ShopDbContext has the unique key (Email) on public.shop_customers, which the snapshot lacks.");
    }

    [Fact]
    public void Spec0152_FR021_ATableExcludedFromTheMigrations_IsComparedInTheColumnsTheModelMaps() {
        // The customers are somebody else's table, of which the context maps the key and one column.
        using var context = new BorrowingDbContext(
            new DbContextOptionsBuilder<BorrowingDbContext>().UseNpgsql(Unreachable).Options);

        EntityFrameworkSchemaDrift.Compare(context, ShopSnapshot()).Should().BeEmpty();

        var renamed = ShopSnapshot(customers: columns => [.. columns.Select(c => c.Name == "Name" ? c with { Name = "FullName" } : c)]);
        Messages(EntityFrameworkSchemaDrift.Compare(context, renamed)).Should().Equal(
            "column public.shop_customers.\"Name\" of BorrowingDbContext is missing from the snapshot.");
    }

    [Fact]
    public void ATableOnlyOneSideKnows_IsANote_NotADifference() {
        // The SQL tier's own table is in the snapshot alone; shop_orders moved off the plan and the model still maps it.
        var snapshot = ShopSnapshot() with {
            Tables = [
                .. ShopSnapshot().Tables.Where(t => t.Name != "shop_orders"),
                Table("public", "audit_entries", ["id"], Column("id", "int8"))
            ]
        };
        var notes = new List<string>();

        var differences = SchemaDrift.CompareModelWithNotes(snapshot, EntityFrameworkSchemaDrift.Describe(Shop()),
            nameof(ShopDbContext), notes);

        differences.Should().BeEmpty();
        notes.Should().Equal("ShopDbContext maps public.shop_orders, which the snapshot does not describe; not compared.");

        // A context of another database: none of its tables is in the snapshot, and one note says so.
        notes.Clear();
        SchemaDrift.CompareModelWithNotes(snapshot with { Tables = [snapshot.Tables[^1]] },
            EntityFrameworkSchemaDrift.Describe(Shop()), nameof(ShopDbContext), notes).Should().BeEmpty();
        notes.Should().ContainSingle().Which.Should().StartWith("None of the 2 table(s) ShopDbContext maps is in the snapshot");
    }

    [Fact]
    public void TheSnapshotsTablesNoModelMaps_AreThoseBesideTheComparedOnes() {
        // Beside the compared tables: the same stream and schema. Another stream's table, another schema's, and a view
        // are not the models' business.
        var snapshot = ShopSnapshot() with {
            Tables = [
                .. ShopSnapshot().Tables,
                Table("public", "audit_entries", ["id"], Column("id", "int8")),
                Table("public", "order_totals", [], Column("total", "numeric")) with { Kind = SchemaTableKind.View },
                Table("public", "elarion_audit_log", ["id"], Column("id", "int8")) with { Stream = "Elarion.Auditing" },
                Table("reporting", "daily_sales", ["day"], Column("day", "date"))
            ]
        };
        var matched = new List<SchemaTable>();

        SchemaDrift.CompareModelWithNotes(snapshot, EntityFrameworkSchemaDrift.Describe(Shop()), nameof(ShopDbContext),
            [], matched).Should().BeEmpty();

        matched.Select(t => t.QualifiedName).Should().BeEquivalentTo("public.shop_customers", "public.shop_orders");
        SchemaDrift.UnmappedTables(snapshot, matched).Select(t => t.QualifiedName).Should().Equal("public.audit_entries");
        SchemaDrift.UnmappedTables(snapshot, []).Should().BeEmpty("nothing compared, nothing beside it");
    }

    [Fact]
    public async Task DbStatus_NotesTheSqlTiersOwnTable_WithoutFailing() {
        // The plan also creates a table the SQL tier owns, which no context maps.
        var services = SqliteShopServices(fixture.CreateConnectionString(),
            "CREATE TABLE audit_entries (id INTEGER PRIMARY KEY, message TEXT NOT NULL);");

        (await RunAsync(services, "db", "snapshot")).ExitCode.Should().Be(0);
        (await RunAsync(services, "db", "migrate")).ExitCode.Should().Be(0);
        var status = await RunAsync(services, "db", "status");

        status.ExitCode.Should().Be(0, status.Output);
        Lines(status.Output, "note      ").Should().Equal(
            "The snapshot describes audit_entries, which no EF Core context maps: the SQL tier's own tables, or tables a "
            + "context no longer maps; not compared.");
        status.Output.Should().Contain("ShopDbContext matches the schema snapshot (2 table(s) compared).");

        // A snapshot named on the command line must exist; only the default path may be missing.
        var mistyped = await RunAsync(services, "db", "status", "--snapshot", "nope.json");
        mistyped.ExitCode.Should().Be(2, mistyped.Output);
        mistyped.Output.Should().Contain("--snapshot names nope.json, which does not exist.");
    }

    [Fact]
    public void AQuotedPascalCaseTableInASchema_IsMatchedByItsRealSpelling() {
        var described = EntityFrameworkSchemaDrift.Describe(Ledger());
        described.Tables.Should().ContainSingle().Which.Columns.Select(c => (c.Name, c.Type)).Should().BeEquivalentTo([
            ("InvoiceId", "uuid"), ("Note", "text"), ("Number", "varchar"), ("Tags", "_int4")]);

        EntityFrameworkSchemaDrift.Compare(Ledger(), LedgerSnapshot("Billing", "Invoices", "InvoiceId")).Should().BeEmpty();

        // PostgreSQL keeps a quoted name's case and EF Core quotes every name: a table or column the database spells
        // otherwise is one EF Core cannot read.
        Messages(EntityFrameworkSchemaDrift.Compare(Ledger(), LedgerSnapshot("billing", "invoices", "invoiceid")))
            .Should().Equal(
                "LedgerDbContext maps the table \"Billing\".\"Invoices\", which the snapshot spells billing.invoices; EF Core quotes every name, so it reads a table that does not exist.",
                "LedgerDbContext maps the column billing.invoices.\"InvoiceId\", which the snapshot spells invoiceid; EF Core quotes every name, so it reads a column that does not exist.");
    }

    [Fact]
    public void AContextOfAnotherProvider_IsNotCompared() {
        var notes = new List<string>();

        SchemaDrift.CompareModelWithNotes(ShopSnapshot() with { Provider = "sqlite", DefaultSchema = null },
            EntityFrameworkSchemaDrift.Describe(Shop()), nameof(ShopDbContext), notes).Should().BeEmpty();

        notes.Should().Equal("ShopDbContext maps a postgresql database and the snapshot describes a sqlite one; its model is not compared.");
    }

    [Theory]
    [InlineData("integer", "int4")]
    [InlineData("bigint", "int8")]
    [InlineData("smallint", "int2")]
    [InlineData("double precision", "float8")]
    [InlineData("real", "float4")]
    [InlineData("boolean", "bool")]
    [InlineData("character varying(200)", "varchar")]
    [InlineData("character(2)", "bpchar")]
    [InlineData("numeric(18,2)", "numeric")]
    [InlineData("timestamp with time zone", "timestamptz")]
    [InlineData("timestamp(3) without time zone", "timestamp")]
    [InlineData("time with time zone", "timetz")]
    [InlineData("text[]", "_text")]
    [InlineData("integer[]", "_int4")]
    [InlineData("uuid", "uuid")]
    [InlineData("jsonb", "jsonb")]
    [InlineData("public.order_status", "order_status")]
    [InlineData("\"Billing\".\"InvoiceState\"", "InvoiceState")]
    public void APostgreSqlStoreType_IsTheCatalogsTypeName(string storeType, string catalogType) {
        EntityFrameworkSchemaDrift.CatalogType("postgresql", storeType).Should().Be(catalogType);
    }

    [Fact]
    public async Task OnSqlite_AContextAgreesWithTheSchemaItsCreateScriptMade_WhateverTheCaseOfTheNames() {
        var connectionString = fixture.CreateConnectionString();
        await using (var context = new ShopDbContext(new DbContextOptionsBuilder<ShopDbContext>().UseSqlite(connectionString).Options))
            (await context.Database.EnsureCreatedAsync(TestToken)).Should().BeTrue();
        var snapshot = await DescribeSqliteAsync(connectionString);

        await using var shop = new ShopDbContext(new DbContextOptionsBuilder<ShopDbContext>().UseSqlite(connectionString).Options);
        EntityFrameworkSchemaDrift.Compare(shop, snapshot).Should().BeEmpty();

        // SQLite compares names without case, quoted or not: a name the database spells otherwise is the same name.
        var lowered = snapshot with {
            Tables = [.. snapshot.Tables.Select(t => t with { Columns = [.. t.Columns.Select(c => c with { Name = c.Name.ToLowerInvariant() })] })]
        };
        EntityFrameworkSchemaDrift.Compare(shop, lowered).Should().BeEmpty();
    }

    [Fact]
    public async Task DbStatus_FailsOnAModelThatDiffersFromTheSnapshot_AndDbSnapshotReportsIt() {
        var connectionString = fixture.CreateConnectionString();
        var services = SqliteShopServices(connectionString);

        var written = await RunAsync(services, "db", "snapshot");
        written.ExitCode.Should().Be(0, written.Output);
        written.Output.Should().NotContain("model ").And.NotContain("note ")
            .And.Contain("ShopDbContext matches the schema snapshot (2 table(s) compared).");
        (await RunAsync(services, "db", "migrate")).ExitCode.Should().Be(0);
        var agreeing = await RunAsync(services, "db", "status");
        agreeing.ExitCode.Should().Be(0, agreeing.Output);
        agreeing.Output.Should().NotContain("model ")
            .And.Contain("ShopDbContext matches the schema snapshot (2 table(s) compared).");

        // A second context whose model did not follow the scripts: a column renamed, another type, another nullability.
        services.AddElarionDbContext<DriftedShopDbContext>((options, connection) => options.UseSqlite(connection));
        var drifted = await RunAsync(services, "db", "status");
        drifted.ExitCode.Should().Be(1, drifted.Output);
        Lines(drifted.Output, "model     ").Should().BeEquivalentTo(
            "column shop_customers.Email is nullable in the snapshot, NOT NULL in DriftedShopDbContext.",
            "column shop_orders.\"Amount\" of DriftedShopDbContext is missing from the snapshot.",
            "column shop_orders.Total is in the snapshot but not in DriftedShopDbContext.",
            "column shop_orders.Status has the type TEXT in the snapshot, INTEGER in DriftedShopDbContext.");
        // Only the context that agrees says so.
        drifted.Output.Should().Contain("\nShopDbContext matches the schema snapshot")
            .And.NotContain("DriftedShopDbContext matches");

        var reported = await RunAsync(services, "db", "snapshot");
        reported.ExitCode.Should().Be(0, reported.Output);
        Lines(reported.Output, "model     ").Should().HaveCount(4);
        reported.Output.Should().Contain("An EF Core model differs from the schema the plan makes");
    }

    private static ShopDbContext Shop() {
        return new ShopDbContext(new DbContextOptionsBuilder<ShopDbContext>().UseNpgsql(Unreachable).Options);
    }

    private static LedgerDbContext Ledger() {
        return new LedgerDbContext(new DbContextOptionsBuilder<LedgerDbContext>().UseNpgsql(Unreachable).Options);
    }

    /// <summary>The schema ShopDbContext's create script makes on PostgreSQL, as <c>db snapshot</c> records it.</summary>
    private static SchemaSnapshot ShopSnapshot(Func<IReadOnlyList<SchemaColumn>, IReadOnlyList<SchemaColumn>>? customers = null,
        Func<IReadOnlyList<SchemaColumn>, IReadOnlyList<SchemaColumn>>? orders = null) {
        IReadOnlyList<SchemaColumn> customerColumns = [
            Column("Id", "uuid"), Column("Name", "varchar"), Column("Email", "text", nullable: true)
        ];
        IReadOnlyList<SchemaColumn> orderColumns = [
            Column("Id", "uuid"), Column("CustomerId", "uuid"), Column("Total", "numeric"), Column("Status", "varchar"),
            Column("PlacedAt", "timestamptz")
        ];
        return new SchemaSnapshot {
            Provider = "postgresql",
            DefaultSchema = "public",
            Tables = [
                Table("public", "shop_customers", ["Id"], [.. (customers ?? (c => c))(customerColumns)]) with {
                    UniqueKeys = [["Email"]]
                },
                Table("public", "shop_orders", ["Id"], [.. (orders ?? (c => c))(orderColumns)])
            ]
        };
    }

    private static SchemaSnapshot LedgerSnapshot(string schema, string table, string key) {
        return new SchemaSnapshot {
            Provider = "postgresql",
            DefaultSchema = "public",
            Tables = [
                Table(schema, table, [key], Column(key, "uuid"), Column("Number", "varchar"),
                    Column("Note", "text", nullable: true), Column("Tags", "_int4"))
            ]
        };
    }

    private static SchemaTable Table(string? schema, string name, IReadOnlyList<string> key, params SchemaColumn[] columns) {
        return new SchemaTable { Schema = schema, Name = name, PrimaryKey = key, Columns = columns };
    }

    private static SchemaColumn Column(string name, string type, bool nullable = false) {
        return new SchemaColumn { Name = name, Type = type, Nullable = nullable };
    }

    private static IEnumerable<string> Messages(IEnumerable<SchemaDifference> differences) {
        return differences.Select(d => d.Message);
    }

    private static IEnumerable<string> Lines(string output, string prefix) {
        return output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith(prefix, StringComparison.Ordinal))
            .Select(l => l[prefix.Length..]);
    }

    private static async Task<SchemaSnapshot> DescribeSqliteAsync(string connectionString) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(connectionString);
        await using var provider = services.BuildServiceProvider();
        return await provider.GetRequiredService<IMigrationDatabaseTools>().DescribeAsync(
            new SchemaDescribeOptions {
                ExcludedHistories = [new MigrationHistoryLocation { TableName = "elarion_schema_history" }]
            },
            TestToken);
    }

    /// <summary>
    /// A host on SQLite whose plan creates ShopDbContext's tables from its create script (with <paramref name="sqlTier"/>'s
    /// statements after it), and registers the context.
    /// </summary>
    private static ServiceCollection SqliteShopServices(string connectionString, string? sqlTier = null) {
        string script;
        using (var context = new ShopDbContext(new DbContextOptionsBuilder<ShopDbContext>().UseSqlite("Data Source=:memory:").Options))
            script = context.Database.GenerateCreateScript() + (sqlTier is null ? "" : "\n" + sqlTier);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(connectionString);
        services.AddElarionDbContext<ShopDbContext>((options, connection) => options.UseSqlite(connection));
        services.AddEntityFrameworkCreateScripts();
        services.AddElarionMigrations(o => {
            o.ApplyOnStartup = false;
            o.AddStepSource(new CreateScript(script));
        });
        return services;
    }

    private async Task<(int ExitCode, string Output)> RunAsync(IServiceCollection services, params string[] args) {
        var output = new StringWriter();
        var environment = new CommandHostEnvironment {
            ApplicationName = typeof(ShopDbContext).Assembly.GetName().Name!, ContentRootPath = _contentRoot
        };
        var exitCode = await ElarionCommands.RunAsync(services, environment, args, output, TestToken);
        return (exitCode ?? -1, output.ToString());
    }

    /// <summary>The context's create script as the stream's first versioned script, which a test cannot embed.</summary>
    private sealed class CreateScript(string script) : IMigrationStepSource {
        public MigrationStepSet Discover(IServiceProvider services) {
            const string name = "V1__create_schema.sql";
            MigrationScriptDiscovery.TryParseScriptName(name, out var version, out var description, out _, out _);
            var sql = MigrationChecksum.Normalize(script);
            return new MigrationStepSet {
                Steps = [
                    new ScriptMigrationStep {
                        ResourceName = name, ScriptName = name, Sql = sql, ContentChecksum = MigrationChecksum.Compute(sql),
                        NoTransaction = false, ParsedVersion = version, ScriptDescription = description, IsBaseline = false
                    }
                ],
                Errors = []
            };
        }
    }

    private sealed class CommandHostEnvironment : IHostEnvironment {
        public string EnvironmentName { get; set; } = Environments.Development;

        public required string ApplicationName { get; set; }

        public required string ContentRootPath { get; set; }

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

/// <summary>
/// ShopDbContext's tables as a model that did not follow the scripts: <c>Total</c> mapped to the column <c>Amount</c>, the
/// status stored as a number, the email required.
/// </summary>
public sealed class DriftedShopDbContext(DbContextOptions<DriftedShopDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<ShopCustomer>(customer => {
            customer.ToTable("shop_customers");
            customer.Property(c => c.Name).HasMaxLength(200);
            customer.Property(c => c.Email).IsRequired();
            customer.HasIndex(c => c.Email).IsUnique();
        });
        modelBuilder.Entity<ShopOrder>(order => {
            order.ToTable("shop_orders");
            order.Property(o => o.Total).HasColumnName("Amount").HasPrecision(18, 2);
            order.Property(o => o.Status).HasConversion<int>();
            order.HasOne<ShopCustomer>().WithMany().HasForeignKey(o => o.CustomerId);
        });
    }
}

/// <summary>A context that reads the name of a customer whose table another part of the application keeps.</summary>
public sealed class BorrowingDbContext(DbContextOptions<BorrowingDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<BorrowedCustomer>(customer => {
            customer.ToTable("shop_customers", static table => table.ExcludeFromMigrations());
            customer.Property(c => c.Name).HasMaxLength(200);
        });
    }
}

/// <summary>What <see cref="BorrowingDbContext"/> needs of a customer.</summary>
public sealed class BorrowedCustomer {
    public Guid Id { get; init; }

    public required string Name { get; init; }
}

/// <summary>A table as EF Core names it on Npgsql: a PascalCase table in a PascalCase schema, quoted wherever it is written.</summary>
public sealed class LedgerDbContext(DbContextOptions<LedgerDbContext> options) : DbContext(options) {
    public DbSet<LedgerInvoice> Invoices => Set<LedgerInvoice>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<LedgerInvoice>(invoice => {
            invoice.ToTable("Invoices", "Billing");
            invoice.HasKey(i => i.InvoiceId);
            invoice.Property(i => i.Number).HasMaxLength(30);
        });
    }
}

public sealed class LedgerInvoice {
    public Guid InvoiceId { get; set; }

    public required string Number { get; set; }

    public string? Note { get; set; }

    public int[] Tags { get; set; } = [];
}
