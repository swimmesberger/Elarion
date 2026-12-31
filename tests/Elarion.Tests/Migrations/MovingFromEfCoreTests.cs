using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Identity.PostgreSql;
using Elarion.Migrations;
using Elarion.Migrations.EntityFrameworkCore;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// Carries out the steps of docs/capabilities/moving-from-ef-core.mdx on an application whose database EF Core migrations
/// made (spec 0152, FR-021 and SC-002), on real PostgreSQL. After part one and after each step of part two, the deployed
/// database is migrated and a new one is created, and both have the same schema. Change the page with it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class MovingFromEfCoreTests : IClassFixture<PostgreSqlMigrationsFixture>, IDisposable {
    private const string LastEfMigration = "20260101000300";

    private readonly PostgreSqlMigrationsFixture _fixture;
    private readonly string _contentRoot = Path.Combine(Path.GetTempPath(), "elarion_moving_" + Guid.CreateVersion7().ToString("N"));

    // The scripts of the application's own stream, which grow step by step.
    private readonly List<(string FileName, string Text)> _scripts = [];

    public MovingFromEfCoreTests(PostgreSqlMigrationsFixture fixture) {
        _fixture = fixture;
        Directory.CreateDirectory(_contentRoot);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() {
        Directory.Delete(_contentRoot, recursive: true);
    }

    [Fact]
    public async Task Spec0152_SC002_EveryStepOfTheMove_LeavesADeployedAndANewDatabaseWithOneSchema() {
        Assert.SkipUnless(_fixture.IsAvailable, _fixture.SkipReason);

        // Part one, step 1: the old release has run every EF Core migration, through the migration plan.
        var deployed = await _fixture.CreateDatabaseAsync(Ct);
        await SucceedsAsync(Services(deployed, efMigrations: true, stores: false, context: true), "db", "migrate");
        var password = PostgreSqlIdentityFixture.NewPassword();
        var user = await SignUpOnEfCoreAsync(deployed, password);
        await ExecuteAsync(deployed,
            $"INSERT INTO orders (id, user_id, number, channels) VALUES ('{Guid.CreateVersion7()}', '{user}', 'A-1', 'Email, Phone')");

        // Steps 2 to 4: the context is on the session, the stores of the session replace the old ones, and the baseline
        // script stands for the EF Core migrations, which are still in the plan when it is written.
        await DumpBaselineAsync();
        await SucceedsAsync(Host(deployed), "db", "snapshot");

        await BothMigrateAsync(deployed, Host);
        await AccountIsTheSameAsync(deployed, user, password);
        await OneUnitOfWorkAsync(deployed, user);

        // Part two, step 5: what needs a script first. The set of flags is text, and the session stores a number.
        _scripts.Add(("V20260201000100__order_channels_as_numbers.sql",
            """
            ALTER TABLE orders ALTER COLUMN channels TYPE integer USING
                CASE WHEN channels LIKE '%Email%' THEN 1 ELSE 0 END + CASE WHEN channels LIKE '%Phone%' THEN 2 ELSE 0 END;
            """));
        await SucceedsAsync(Host(deployed), "db", "snapshot");
        await BothMigrateAsync(deployed, Host);

        // The table moves: the session reads what the context wrote, and writes what the context reads.
        await using (var provider = Host(deployed).BuildServiceProvider())
        await using (var scope = provider.CreateAsyncScope()) {
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            var context = scope.ServiceProvider.GetRequiredService<MovingDbContextWithNumbers>();
            var old = (await session.QueryAsync<MovingOrderRow>($"{MovingOrderRow.Select} WHERE number = 'A-1'", Ct)).Single();
            old.Channels.Should().Be(OrderChannels.Email | OrderChannels.Phone);
            var written = await session.InsertAsync(new MovingOrderRow {
                Id = Guid.CreateVersion7(), UserId = user, Number = "A-2", Channels = OrderChannels.Phone
            }, Ct);
            (await context.Orders.AsNoTracking().SingleAsync(order => order.Id == written.Id, Ct)).Channels
                .Should().Be(OrderChannels.Phone);
        }

        // Step 6: the last context goes, and with it EF Core's own history table.
        _scripts.Add(("V20260301000100__without_ef_core.sql", "DROP TABLE IF EXISTS \"__EFMigrationsHistory\";"));
        await SucceedsAsync(WithoutContext(deployed), "db", "snapshot");
        await BothMigrateAsync(deployed, WithoutContext);
        await AccountIsTheSameAsync(deployed, user, password);
        (await PostgreSqlIdentityMigrationTests.ScalarAsync(deployed,
            "SELECT count(*) FROM pg_tables WHERE tablename LIKE '%EFMigrations%'")).Should().Be(0);
        (await PostgreSqlIdentityMigrationTests.ScalarAsync(deployed, "SELECT count(*) FROM orders")).Should().Be(4);
    }

    // The old release called MigrateAsync itself, so the plan has no history of the database; the new one takes it over in one
    // start, together with a script of its own, and without a context.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0012_FR020_ADatabaseThatOnlyEfCoreMigrated_MovesInOneStart(bool snakeCase) {
        Assert.SkipUnless(_fixture.IsAvailable, _fixture.SkipReason);
        await DumpBaselineAsync();
        _scripts.Add(("V20260201000100__move.sql", "ALTER TABLE orders ADD COLUMN note text; UPDATE orders SET note = number;"));
        var deployed = await _fixture.CreateDatabaseAsync(Ct);
        await MigrateOnEfCoreAsync(deployed, snakeCase);
        var password = PostgreSqlIdentityFixture.NewPassword();
        var user = await SignUpOnEfCoreAsync(deployed, password);
        await ExecuteAsync(deployed,
            $"INSERT INTO orders (id, user_id, number, channels) VALUES ('{Guid.CreateVersion7()}', '{user}', 'A-1', 'Email')");

        var status = await RunAsync(WithoutContext(deployed), "db", "status");
        status.ExitCode.Should().Be(1, status.Output);
        status.Output.Should().Contain($"pending   B{LastEfMigration}__baseline.sql").And.NotContain("invalid");
        var moved = await RunAsync(WithoutContext(deployed), "db", "migrate");
        moved.ExitCode.Should().Be(0, moved.Output);
        moved.Output.Should().Contain($"satisfied B{LastEfMigration}__baseline.sql").And.Contain("applied   V20260201000100__move.sql");

        await SucceedsAsync(WithoutContext(deployed), "db", "snapshot");
        await BothMigrateAsync(deployed, WithoutContext);
        await AccountIsTheSameAsync(deployed, user, password);
        (await PostgreSqlIdentityMigrationTests.ScalarAsync(deployed, "SELECT count(*) FROM orders WHERE note = 'A-1'")).Should().Be(1);
        (await PostgreSqlIdentityMigrationTests.ScalarAsync(deployed,
            $"SELECT count(*) FROM elarion_schema_history WHERE version = '{LastEfMigration}' AND outcome = 'baseline'")).Should().Be(1);
    }

    [Theory]
    [InlineData("20260101000200_Settings", "did not run '20260101000300_Orders'")]
    [InlineData(null, "does not know '20260101000400_Later'")]
    public async Task Spec0012_FR021_ADatabaseThatEfCoreLeftInAnotherState_IsRefusedBeforeAnyStep(string? target, string reason) {
        Assert.SkipUnless(_fixture.IsAvailable, _fixture.SkipReason);
        await DumpBaselineAsync();
        var deployed = await _fixture.CreateDatabaseAsync(Ct);
        await MigrateOnEfCoreAsync(deployed, snakeCase: false, target);
        if (target is null)
            await ExecuteAsync(deployed, "INSERT INTO \"__EFMigrationsHistory\" VALUES ('20260101000400_Later', '10.0.0')");
        var before = await SchemaAsync(deployed);

        var status = await RunAsync(Host(deployed), "db", "status");
        status.ExitCode.Should().Be(1, status.Output);
        status.Output.Should().Contain("invalid").And.Contain(reason);
        var refused = await RunAsync(Host(deployed), "db", "migrate");
        refused.ExitCode.Should().Be(1, refused.Output);
        refused.Output.Should().Contain(reason);

        // The accounts' stream runs before the application's and would have changed its tables.
        (await SchemaAsync(deployed)).Should().BeEquivalentTo(before);
        if (target is not null) return;
        await SucceedsAsync(Host(deployed), "db", "baseline", LastEfMigration);
        await BothMigrateAsync(deployed, Host);
    }

    // An application that keeps its EF Core migrations and has the script for new databases only.
    [Theory]
    [InlineData("20260101000200_Settings")]
    [InlineData(null)]
    public async Task Spec0012_FR023_WhileThePlanHoldsTheEfCoreMigrations_ADatabaseMayBeBehindTheScript(string? target) {
        Assert.SkipUnless(_fixture.IsAvailable, _fixture.SkipReason);
        await DumpBaselineAsync();
        var deployed = await _fixture.CreateDatabaseAsync(Ct);
        await MigrateOnEfCoreAsync(deployed, snakeCase: false, target);

        await BothMigrateAsync(deployed, database => Services(database, efMigrations: true, stores: true, context: true));
    }

    // ---- The steps ------------------------------------------------------------------------------------

    private static async Task MigrateOnEfCoreAsync(string database, bool snakeCase, string? target = null) {
        var options = new DbContextOptionsBuilder<MovingDbContext>().UseNpgsql(database);
        if (snakeCase) options.UseSnakeCaseNamingConvention();
        await using var context = new MovingDbContext(options.Options);
        await context.Database.MigrateAsync(target, Ct);
        (await PostgreSqlIdentityMigrationTests.ScalarAsync(database,
                "SELECT count(*) FROM pg_attribute WHERE attrelid = '\"__EFMigrationsHistory\"'::regclass AND attname = 'migration_id'"))
            .Should().Be(snakeCase ? 1L : 0L);
    }

    private async Task DumpBaselineAsync() {
        var scratch = await _fixture.CreateDatabaseAsync(Ct);
        await SucceedsAsync(Services(scratch, efMigrations: true, stores: true, context: true), "db", "dump", "--adopted",
            "--tool", $"docker exec -e PGUSER -e PGPASSWORD -e PGDATABASE {_fixture.ContainerId} pg_dump");
        var file = $"B{LastEfMigration}__baseline.sql";
        _scripts.Add((file, await File.ReadAllTextAsync(Path.Combine(_contentRoot, "Migrations", file), Ct)));
    }

    // Migrates the deployed database and a new one with the application as it is now, and compares the two.
    private async Task BothMigrateAsync(string deployed, Func<string, IServiceCollection> application) {
        var created = await _fixture.CreateDatabaseAsync(Ct);
        foreach (var database in new[] { deployed, created }) {
            await SucceedsAsync(application(database), "db", "migrate");
            await SucceedsAsync(application(database), "db", "status");
        }

        var expected = await SchemaAsync(created);
        expected.Should().HaveCountGreaterThan(60);
        (await SchemaAsync(deployed)).Should().BeEquivalentTo(expected);
    }

    // SC-002: what a context wrote and what the session wrote commit together, and are gone together.
    private async Task OneUnitOfWorkAsync(string database, Guid user) {
        await using var provider = Host(database).BuildServiceProvider();
        foreach (var commit in new[] { true, false }) {
            await using var scope = provider.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<MovingDbContext>();
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            await using (var transaction = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                context.Orders.Add(new MovingOrder { Id = Guid.CreateVersion7(), UserId = user, Number = $"C-{commit}" });
                (await session.QueryValueAsync<long>($"SELECT count(*) FROM orders WHERE number = {$"C-{commit}"}", Ct))
                    .Should().Be(0, "a statement of the session does not see what the context has not saved");
                await context.SaveChangesAsync(Ct);
                (await session.QueryValueAsync<long>($"SELECT count(*) FROM orders WHERE number = {$"C-{commit}"}", Ct))
                    .Should().Be(1);
                await session.ExecuteAsync(
                    $"INSERT INTO orders (id, user_id, number, channels) VALUES ({Guid.CreateVersion7()}, {user}, {$"S-{commit}"}, 'None')", Ct);
                if (commit) await transaction.CommitAsync(Ct);
            }
        }

        (await PostgreSqlIdentityMigrationTests.ScalarAsync(database, "SELECT count(*) FROM orders WHERE number IN ('C-True', 'S-True')"))
            .Should().Be(2);
        (await PostgreSqlIdentityMigrationTests.ScalarAsync(database, "SELECT count(*) FROM orders WHERE number IN ('C-False', 'S-False')"))
            .Should().Be(0);
    }

    private static async Task<Guid> SignUpOnEfCoreAsync(string database, string password) {
        var services = new ServiceCollection();
        PostgreSqlIdentityFixture.AddWebParts(services);
        services.AddDbContext<AccountsDbContext>(options => options.UseNpgsql(database));
        services.AddElarionIdentity<ApplicationUser, ApplicationRole>().AddEntityFrameworkStores<AccountsDbContext>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var user = new ApplicationUser { UserName = "jane", Email = "jane@example.test" };
        var created = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().CreateAsync(user, password);
        created.Succeeded.Should().BeTrue(created.ToString());
        await ExecuteAsync(database, "UPDATE users SET display_name = 'Jane'");
        return user.Id;
    }

    private async Task AccountIsTheSameAsync(string database, Guid id, string password) {
        await using var provider = WithoutContext(database).BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<SqlUser>>();
        var user = (await users.FindByNameAsync("jane"))!;
        user.Id.Should().Be(id);
        user.DisplayName.Should().Be("Jane");
        (await users.CheckPasswordAsync(user, password)).Should().BeTrue();
    }

    // ---- The application ------------------------------------------------------------------------------

    private IServiceCollection Host(string database) {
        return Services(database, efMigrations: false, stores: true, context: true);
    }

    private IServiceCollection WithoutContext(string database) {
        return Services(database, efMigrations: false, stores: true, context: false);
    }

    private IServiceCollection Services(string database, bool efMigrations, bool stores, bool context) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(database);
        if (context) {
            // The model follows the scripts: the channels are text until the script that makes them numbers is there.
            if (_scripts.Any(static script => script.FileName.Contains("as_numbers", StringComparison.Ordinal)))
                services.AddElarionDbContext<MovingDbContextWithNumbers>((options, connection) => options.UseNpgsql(connection));
            else
                services.AddElarionDbContext<MovingDbContext>((options, connection) => options.UseNpgsql(connection));
            services.AddEntityFrameworkCreateScripts();
        }

        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            if (efMigrations) options.AddEntityFrameworkMigrations<MovingDbContext>();
            options.AddStepSource(new WrittenScripts([.. _scripts]));
        });
        if (!stores) return services;

        services.AddElarionSqlSettings();
        PostgreSqlIdentityFixture.AddWebParts(services);
        services.AddElarionIdentity<SqlUser, SqlRole>().AddElarionPostgreSqlStores<SqlUser, SqlRole, Guid>();
        return services;
    }

    private async Task SucceedsAsync(IServiceCollection services, params string[] args) {
        var (exitCode, output) = await RunAsync(services, args);
        exitCode.Should().Be(0, $"{string.Join(' ', args)}: {output}");
    }

    private async Task<(int ExitCode, string Output)> RunAsync(IServiceCollection services, params string[] args) {
        var output = new StringWriter();
        var exitCode = await ElarionCommands.RunAsync(services, new TestHostEnvironment { ContentRootPath = _contentRoot }, args, output, Ct);
        return (exitCode ?? -1, output.ToString());
    }

    private static Task ExecuteAsync(string database, string sql) {
        return PostgreSqlIdentityMigrationTests.ExecuteAsync(database, sql);
    }

    // Every column, constraint and index, a line each, without the tables in which the migrations keep their history.
    private static async Task<List<string>> SchemaAsync(string database) {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            """
            SELECT line FROM (
                SELECT a.attrelid::regclass::text || '.' || a.attname || ' ' || format_type(a.atttypid, a.atttypmod)
                       || CASE WHEN a.attnotnull THEN ' not null' ELSE '' END || a.attidentity::text
                       || coalesce(' default ' || pg_get_expr(d.adbin, d.adrelid), '') AS line, c.relname
                FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid
                LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
                WHERE c.relnamespace = 'public'::regnamespace AND c.relkind IN ('r', 'v') AND a.attnum > 0 AND NOT a.attisdropped
                UNION ALL
                SELECT conrelid::regclass::text || ' ' || conname || ' ' || pg_get_constraintdef(o.oid), c.relname
                FROM pg_constraint o JOIN pg_class c ON c.oid = o.conrelid WHERE o.connamespace = 'public'::regnamespace
                UNION ALL
                SELECT indexdef, tablename FROM pg_indexes WHERE schemaname = 'public'
            ) every_line
            WHERE relname NOT LIKE '%schema\_history' AND relname <> '__EFMigrationsHistory'
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var lines = new List<string>();
        while (await reader.ReadAsync(Ct)) lines.Add(reader.GetString(0));
        return lines;
    }

    private sealed class TestHostEnvironment : IHostEnvironment {
        public string EnvironmentName { get; set; } = Environments.Development;

        public string ApplicationName { get; set; } = "Elarion.Tests";

        public string ContentRootPath { get; set; } = "";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

/// <summary>How a customer is told about an order.</summary>
[Flags]
public enum OrderChannels {
    None = 0,
    Email = 1,
    Phone = 2
}

/// <summary>The table before it moves: an entity of the context.</summary>
public sealed class MovingOrder {
    public required Guid Id { get; init; }

    public required Guid UserId { get; init; }

    public required string Number { get; set; }

    public OrderChannels Channels { get; set; }
}

/// <summary>The table after it moved: a record of the session, over the names the database has.</summary>
[SqlRecord("orders")]
public sealed partial record MovingOrderRow {
    [SqlKey] public required Guid Id { get; init; }

    public required Guid UserId { get; init; }

    public required string Number { get; init; }

    public OrderChannels Channels { get; init; }
}

/// <summary>
/// The context of the application that moves. Its accounts are no part of it any more; the user an order refers to is a
/// row of the stores' table, so the context maps that table without migrating it.
/// </summary>
public sealed class MovingDbContext(DbContextOptions<MovingDbContext> options) : DbContext(options) {
    public DbSet<MovingOrder> Orders => Set<MovingOrder>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        MapOrders(modelBuilder).HasConversion<string>();
    }

    internal static PropertyBuilder<OrderChannels> MapOrders(ModelBuilder model) {
        model.Entity<MovingUser>(static user => {
            user.ToTable("users", static table => table.ExcludeFromMigrations());
            user.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        });
        var order = model.Entity<MovingOrder>();
        order.ToTable("orders");
        order.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        order.Property(row => row.UserId).HasColumnName("user_id");
        order.Property(row => row.Number).HasColumnName("number").HasMaxLength(40);
        order.HasOne<MovingUser>().WithMany().HasForeignKey(row => row.UserId).HasConstraintName("fk_orders_user");
        order.HasIndex(row => row.UserId, "ix_orders_user_id");
        return order.Property(row => row.Channels).HasColumnName("channels");
    }
}

/// <summary>The same context after the script that turns the set of flags into a number.</summary>
public sealed class MovingDbContextWithNumbers(DbContextOptions<MovingDbContextWithNumbers> options) : DbContext(options) {
    public DbSet<MovingOrder> Orders => Set<MovingOrder>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        MovingDbContext.MapOrders(modelBuilder).HasConversion<int>();
    }
}

/// <summary>What the context needs of a user: the key an order refers to.</summary>
public sealed class MovingUser {
    public Guid Id { get; init; }
}

/// <summary>The accounts as the model Elarion shipped until 0.5.2 created them, with a column of the application's own.</summary>
[DbContext(typeof(MovingDbContext))]
[Migration("20260101000100_Accounts")]
public sealed class MovingAccounts : Migration {
    protected override void Up(MigrationBuilder migrationBuilder) {
        migrationBuilder.Sql(PostgreSqlIdentityMigrationTests.EfCoreModel());
        migrationBuilder.Sql("ALTER TABLE users ADD COLUMN display_name text;");
    }
}

/// <summary>The settings table, which an EF Core migration created before its store had a stream of its own.</summary>
[DbContext(typeof(MovingDbContext))]
[Migration("20260101000200_Settings")]
public sealed class MovingSettings : Migration {
    protected override void Up(MigrationBuilder migrationBuilder) {
        migrationBuilder.Sql(
            """
            CREATE TABLE elarion_settings (
                kind character varying(64) NOT NULL,
                owner character varying(256) NOT NULL,
                key character varying(512) NOT NULL,
                value text,
                protection character varying(64),
                updated_on_utc timestamp with time zone NOT NULL,
                version integer NOT NULL,
                CONSTRAINT "PK_elarion_settings" PRIMARY KEY (kind, owner, key)
            );
            """);
    }
}

/// <summary>A table of the application's own that refers to a user.</summary>
[DbContext(typeof(MovingDbContext))]
[Migration("20260101000300_Orders")]
public sealed class MovingOrders : Migration {
    protected override void Up(MigrationBuilder migrationBuilder) {
        migrationBuilder.CreateTable(
            "orders",
            table => new {
                id = table.Column<Guid>(nullable: false),
                user_id = table.Column<Guid>(nullable: false),
                number = table.Column<string>(maxLength: 40, nullable: false),
                channels = table.Column<string>(nullable: false)
            },
            constraints: table => {
                table.PrimaryKey("PK_orders", row => row.id);
                table.ForeignKey("fk_orders_user", row => row.user_id, "users", "id", onDelete: ReferentialAction.Cascade);
            });
        migrationBuilder.CreateIndex("ix_orders_user_id", "orders", "user_id");
    }
}
