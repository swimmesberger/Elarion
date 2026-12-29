using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Identity.PostgreSql;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Identity;

/// <summary>
/// The tables of the Identity stores on the SQL session, and how a database that EF Core's Identity stores wrote is taken
/// over (spec 0139, FR-006 to FR-008), against real PostgreSQL. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlIdentityMigrationTests(PostgreSqlIdentityFixture fixture) : IClassFixture<PostgreSqlIdentityFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0139_FR006_TheTables_AreTheOnesTheEfModelCreates() {
        var ef = await fixture.CreateDatabaseAsync(Ct);
        await ExecuteAsync(ef, EfCoreModel());
        var sql = await fixture.CreateDatabaseAsync(Ct);
        await using (var host = SqlHost<SqlUser, SqlRole, Guid>(sql)) await MigrateAsync(host);

        var expected = await SchemaAsync(ef);
        var actual = await SchemaAsync(sql);

        expected.Should().HaveCountGreaterThan(40);
        actual.Where(static line => !line.Contains("user_passkeys")).Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task Spec0139_FR006_ADatabaseOfTheElarionEfModel_IsAdoptedWithItsAccounts() {
        var database = await fixture.CreateDatabaseAsync(Ct);
        await ExecuteAsync(database, EfCoreModel());
        var password = PostgreSqlIdentityFixture.NewPassword();
        Account account;
        await using (var ef = EfHost<AccountsDbContext>(database)) account = await SeedAsync(ef, password, passkey: false);

        await using var host = SqlHost<SqlUser, SqlRole, Guid>(database, services => services.AddCodeMigration<AddDisplayNameMigration>());
        await MigrateAsync(host);

        await VerifyAsync(host, account, password);
        // Running the plan again finds nothing to do.
        await MigrateAsync(host);
    }

    [Fact]
    public async Task Spec0152_FR012_TheOldModelsTables_WithTextKeys_AreAdoptedAsTheyAre() {
        await AdoptsAsync(".text-keys", "public",
            static database => SqlHost<SqlTextUser, SqlTextRole, string>(database),
            static host => RoundTripAsync<SqlTextUser, SqlTextRole, string>(host, static id => id.Should().NotBeEmpty()));
    }

    [Fact]
    public async Task Spec0152_FR012_TheOldModelsTables_WithNumberedKeysInASchemaUnderAPrefix_AreAdoptedAsTheyAre() {
        await AdoptsAsync(".numbered-keys-in-a-schema", "auth",
            static database => SqlHost<SqlNumberedUser, SqlNumberedRole, int>(database, configure: static options => {
                options.Schema = "auth";
                options.TablePrefix = "acct_";
            }),
            static host => RoundTripAsync<SqlNumberedUser, SqlNumberedRole, int>(host, static id => id.Should().BePositive()));
    }

    [Fact]
    public async Task Spec0152_FR012_TheOldModelsTables_WithTheNamesOfAspNetCore_AreRenamed() {
        await AdoptsAsync(".aspnet-names", "public",
            static database => SqlHost<SqlUser, SqlRole, Guid>(database,
                static services => services.AddCodeMigration<AddDisplayNameMigration>(),
                static options => options.AspNetTables = AspNetIdentityTables.Rename),
            static host => RoundTripAsync<SqlUser, SqlRole, Guid>(host, static id => id.Should().NotBeEmpty()));
    }

    // The plan runs over the old tables and over an empty database, and leaves the same schema in both.
    private async Task AdoptsAsync(
        string shape, string schema, Func<string, ServiceProvider> host, Func<ServiceProvider, Task> use) {
        var old = await fixture.CreateDatabaseAsync(Ct);
        await ExecuteAsync(old, EfCoreModel(shape));
        var fresh = await fixture.CreateDatabaseAsync(Ct);
        await using (var other = host(fresh)) await MigrateAsync(other);

        await using var adopting = host(old);
        await MigrateAsync(adopting);

        var expected = await SchemaAsync(fresh, schema);
        expected.Should().HaveCountGreaterThan(40);
        (await SchemaAsync(old, schema)).Should().BeEquivalentTo(expected);
        await use(adopting);
    }

    [Fact]
    public async Task Spec0139_FR007_StockTables_AreRefusedUntilTheHostSaysWhatToDo() {
        var database = await StockDatabaseAsync();

        await using (var refusing = SqlHost<SqlUser, SqlRole, Guid>(database)) {
            var migrate = () => MigrateAsync(refusing);
            (await migrate.Should().ThrowAsync<Exception>()).Which.ToString().Should()
                .Contain(nameof(PostgreSqlIdentityOptions.AspNetTables)).And.Contain("AspNetUsers");
        }

        await using var ignoring = SqlHost<SqlUser, SqlRole, Guid>(database,
            configure: static options => options.AspNetTables = AspNetIdentityTables.Ignore);
        await MigrateAsync(ignoring);
        (await ScalarAsync(database, "SELECT count(*) FROM users")).Should().Be(0);
        (await ScalarAsync(database, "SELECT count(*) FROM \"AspNetUsers\"")).Should().Be(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("auth")]
    public async Task Spec0139_FR007_StockTables_AreRenamedWithTheirAccounts(string? schema) {
        var database = await StockDatabaseAsync();
        var password = PostgreSqlIdentityFixture.NewPassword();
        Account account;
        await using (var ef = EfHost<StockIdentityContext>(database)) account = await SeedAsync(ef, password, passkey: true);

        void Rename(PostgreSqlIdentityOptions options) {
            options.AspNetTables = AspNetIdentityTables.Rename;
            options.Schema = schema;
        }

        if (schema is null) {
            await using var host = SqlHost<SqlUser, SqlRole, Guid>(database,
                services => services.AddCodeMigration<AddDisplayNameMigration>(), Rename);
            await MigrateAsync(host);
            await VerifyAsync(host, account, password);
            await using var scope = host.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<SqlUser>>();
            var user = (await users.FindByPasskeyIdAsync(account.Passkey!))!;
            (await users.GetPasskeyAsync(user, account.Passkey!)).Should()
                .BeEquivalentTo(PostgreSqlIdentityStoreTests.Passkey(account.Passkey!, 1));
            // The renamed index is the one that says a name is taken, and there is no second one beside it.
            (await scope.ServiceProvider.GetRequiredService<IUserStore<SqlUser>>().CreateAsync(
                new SqlUser { NormalizedUserName = user.NormalizedUserName }, Ct)).Succeeded.Should().BeFalse();
        }
        else {
            await using var host = SqlHost<SchemaUser, SchemaRole, Guid>(database, configure: Rename);
            await MigrateAsync(host);
            await using var scope = host.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<SchemaUser>>();
            var user = await users.FindByNameAsync(account.Name);
            (await users.CheckPasswordAsync(user!, password)).Should().BeTrue();
        }

        // Nothing of the stock names is left, on tables, columns, constraints or indexes.
        var names = await SchemaAsync(database, schema ?? "public");
        names.Where(static line => line.Contains("AspNet") || line.Contains("UserId") || line.Contains("NameIndex")).Should().BeEmpty();
        var fresh = await fixture.CreateDatabaseAsync(Ct);
        await using (var other = SqlHost<SqlUser, SqlRole, Guid>(fresh)) await MigrateAsync(other);
        names.Where(static line => line.StartsWith("index", StringComparison.Ordinal)).Select(Unqualified).Should()
            .BeEquivalentTo((await SchemaAsync(fresh)).Where(static line => line.StartsWith("index", StringComparison.Ordinal))
                .Select(Unqualified).Where(static line => !line.Contains("display_name")));

        static string Unqualified(string line) {
            return line.Replace("auth.", "", StringComparison.Ordinal).Replace("public.", "", StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Spec0139_FR007_AColumnOfTheApplicationInAStockTable_KeepsItsNameAndItsValue() {
        var database = await StockDatabaseAsync();
        await ExecuteAsync(database, """
            ALTER TABLE "AspNetUsers" ADD COLUMN "NickName" text;
            INSERT INTO "AspNetUsers" ("Id", "UserName", "NormalizedUserName", "NickName", "EmailConfirmed", "PhoneNumberConfirmed",
                                       "TwoFactorEnabled", "LockoutEnabled", "AccessFailedCount")
            VALUES (gen_random_uuid(), 'jane', 'JANE', 'JJ', false, false, false, false, 0)
            """);
        await using var host = SqlHost<NickNameUser, SqlRole, Guid>(database,
            configure: static options => options.AspNetTables = AspNetIdentityTables.Rename);
        await MigrateAsync(host);

        await using var scope = host.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<NickNameUser>>();
        var user = (await users.FindByNameAsync("jane"))!;
        user.NickName.Should().Be("JJ");
        user.NickName = "J";
        // A row that never had a concurrency stamp is updated too.
        user.ConcurrencyStamp.Should().BeNull();
        (await users.UpdateSecurityStampAsync(user)).Succeeded.Should().BeTrue();
        (await ScalarAsync(database, "SELECT count(*) FROM users WHERE \"NickName\" = 'J'")).Should().Be(1);
    }

    [Fact]
    public async Task Spec0139_FR006_ATableOfTheSameNameThatIsNoIdentityTable_FailsTheMigrationByName() {
        var database = await fixture.CreateDatabaseAsync(Ct);
        await ExecuteAsync(database, "CREATE TABLE user_tokens (id uuid PRIMARY KEY)");
        await using var host = SqlHost<SqlUser, SqlRole, Guid>(database);

        var migrate = () => MigrateAsync(host);

        (await migrate.Should().ThrowAsync<Exception>()).Which.ToString().Should()
            .Contain("user_tokens.login_provider").And.Contain(nameof(PostgreSqlIdentityOptions.TablePrefix));
        (await ScalarAsync(database, "SELECT count(*) FROM pg_tables WHERE tablename = 'users'")).Should().Be(0);
    }

    [Fact]
    public async Task Spec0139_FR006_TablesWithKeysOfAnotherType_FailTheMigrationByName() {
        var database = await fixture.CreateDatabaseAsync(Ct);
        await using (var text = SqlHost<SqlTextUser, SqlTextRole, string>(database)) await MigrateAsync(text);
        await ExecuteAsync(database, "DROP TABLE elarion_identity_schema_history");
        await using var host = SqlHost<SqlUser, SqlRole, Guid>(database);

        var migrate = () => MigrateAsync(host);

        (await migrate.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain("id is text");
    }

    [Fact]
    public async Task Spec0139_FR008_TextKeys_AreAssignedByTheStore() {
        await using var host = SqlHost<SqlTextUser, SqlTextRole, string>(await fixture.CreateDatabaseAsync(Ct));
        await MigrateAsync(host);

        await RoundTripAsync<SqlTextUser, SqlTextRole, string>(host, static id => Guid.TryParse(id, out _).Should().BeTrue());
    }

    [Fact]
    public async Task Spec0139_FR008_NumberedKeys_InASchemaUnderAPrefix_AreAssignedByTheDatabase() {
        await using var host = SqlHost<SqlNumberedUser, SqlNumberedRole, int>(await fixture.CreateDatabaseAsync(Ct),
            configure: static options => {
                options.Schema = "auth";
                options.TablePrefix = "acct_";
            });
        await MigrateAsync(host);

        await RoundTripAsync<SqlNumberedUser, SqlNumberedRole, int>(host, static id => id.Should().BePositive());
    }

    [Fact]
    public async Task Spec0139_FR001_AccountsInTheCatalog_WorkOnTheCatalogsSessionAndStream() {
        await using var host = SqlHost<SqlUser, SqlRole, Guid>(await fixture.CreateDatabaseAsync(Ct),
            services => services.AddCodeMigration<AddDisplayNameMigration>(),
            static options => options.Store = MigrationStore.Catalog);
        await MigrateAsync(host);

        host.GetServices<MigrationStream>().Should().ContainSingle(static stream => stream.Name == "Elarion.Identity")
            .Which.Store.Should().Be(MigrationStore.Catalog);
        await using (var scope = host.CreateAsyncScope())
            scope.ServiceProvider.GetRequiredService<IdentitySession>().Session.Should().BeAssignableTo<ISqlCatalogSession>();
        await RoundTripAsync<SqlUser, SqlRole, Guid>(host, static id => id.Should().NotBeEmpty());
    }

    private static async Task RoundTripAsync<TUser, TRole, TKey>(ServiceProvider host, Action<TKey> checkKey)
        where TUser : IdentityUser<TKey>, new()
        where TRole : IdentityRole<TKey>, new()
        where TKey : IEquatable<TKey> {
        var user = new TUser { UserName = "jane", Email = "jane@example.test" };
        var password = PostgreSqlIdentityFixture.NewPassword();
        await using (var scope = host.CreateAsyncScope()) {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<TUser>>();
            var roles = scope.ServiceProvider.GetRequiredService<RoleManager<TRole>>();
            (await roles.CreateAsync(new TRole { Name = "editors" })).ThrowOnFailure();
            (await users.CreateAsync(user, password)).ThrowOnFailure();
            (await users.AddToRoleAsync(user, "editors")).ThrowOnFailure();
            (await users.AddClaimAsync(user, new Claim("a", "b"))).ThrowOnFailure();
        }

        checkKey(user.Id);
        await using (var scope = host.CreateAsyncScope()) {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<TUser>>();
            var stored = (await users.FindByIdAsync(await users.GetUserIdAsync(user)))!;
            stored.Id.Should().Be(user.Id);
            (await users.CheckPasswordAsync(stored, password)).Should().BeTrue();
            (await users.GetRolesAsync(stored)).Should().Equal("editors");
            (await users.GetClaimsAsync(stored)).Should().ContainSingle();
            (await users.CreateAsync(new TUser { UserName = "jane" })).Succeeded.Should().BeFalse();
        }
    }

    // ---- What an application on EF Core left behind ---------------------------------------------------

    private sealed record Account(string Name, UserLoginInfo Login, byte[]? Passkey, string RecoveryCode);

    private static async Task<Account> SeedAsync(ServiceProvider ef, string password, bool passkey) {
        await using var scope = ef.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<ApplicationRole>>();
        var role = new ApplicationRole { Name = "editors" };
        (await roles.CreateAsync(role)).ThrowOnFailure();
        (await roles.AddClaimAsync(role, new Claim("permission", "a.read"))).ThrowOnFailure();
        var user = new ApplicationUser { UserName = "jane", Email = "jane@example.test" };
        (await users.CreateAsync(user, password)).ThrowOnFailure();
        (await users.AddToRoleAsync(user, "editors")).ThrowOnFailure();
        (await users.AddClaimAsync(user, new Claim("team", "blue"))).ThrowOnFailure();
        var login = new UserLoginInfo("example", "key-1", "Example");
        (await users.AddLoginAsync(user, login)).ThrowOnFailure();
        (await users.ResetAuthenticatorKeyAsync(user)).ThrowOnFailure();
        var code = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 1))!.Single();
        byte[]? credential = passkey ? [9, 8, 7] : null;
        if (credential is not null)
            (await users.AddOrUpdatePasskeyAsync(user, PostgreSqlIdentityStoreTests.Passkey(credential, 1))).ThrowOnFailure();
        return new Account("jane", login, credential, code);
    }

    private static async Task VerifyAsync(ServiceProvider host, Account account, string password) {
        await using var scope = host.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<SqlUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<SqlRole>>();
        var user = (await users.FindByNameAsync(account.Name))!;
        (await users.CheckPasswordAsync(user, password)).Should().BeTrue();
        (await users.GetRolesAsync(user)).Should().Equal("editors");
        (await users.GetClaimsAsync(user)).Should().ContainSingle().Which.Value.Should().Be("blue");
        (await roles.GetClaimsAsync((await roles.FindByNameAsync("editors"))!)).Should().ContainSingle();
        (await users.FindByLoginAsync(account.Login.LoginProvider, account.Login.ProviderKey))!.Id.Should().Be(user.Id);
        (await users.GetAuthenticatorKeyAsync(user)).Should().NotBeNullOrEmpty();
        (await users.RedeemTwoFactorRecoveryCodeAsync(user, account.RecoveryCode)).Succeeded.Should().BeTrue();
        user.DisplayName = "Jane";
        (await users.UpdateAsync(user)).Succeeded.Should().BeTrue();
    }

    private async Task<string> StockDatabaseAsync() {
        var database = await fixture.CreateDatabaseAsync(Ct);
        await using var ef = EfHost<StockIdentityContext>(database);
        await using var scope = ef.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<StockIdentityContext>().Database.EnsureCreatedAsync(Ct);
        return database;
    }

    private static ServiceProvider EfHost<TContext>(string database) where TContext : DbContext {
        var services = new ServiceCollection();
        PostgreSqlIdentityFixture.AddWebParts(services);
        services.AddDbContext<TContext>(options => options.UseNpgsql(database));
        services.AddElarionIdentity<ApplicationUser, ApplicationRole>(static identity =>
            identity.Stores.SchemaVersion = IdentitySchemaVersions.Version3).AddEntityFrameworkStores<TContext>();
        return services.BuildServiceProvider();
    }

    private static ServiceProvider SqlHost<TUser, TRole, TKey>(
        string database,
        Action<IServiceCollection>? more = null,
        Action<PostgreSqlIdentityOptions>? configure = null)
        where TUser : IdentityUser<TKey>, ISqlRecord<TUser>
        where TRole : IdentityRole<TKey>, ISqlRecord<TRole>
        where TKey : IEquatable<TKey>, IParsable<TKey> {
        var services = new ServiceCollection();
        PostgreSqlIdentityFixture.AddWebParts(services);
        services.AddElarionPostgreSql(database);
        services.AddElarionMigrations(static options => options.ApplyOnStartup = false);
        services.AddElarionIdentity<TUser, TRole>().AddElarionPostgreSqlStores<TUser, TRole, TKey>(configure);
        more?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static Task MigrateAsync(ServiceProvider host) {
        return host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
    }

    // The create script of the EF Core model Elarion shipped until 0.5.2, which no release can write any more (spec 0152).
    internal static string EfCoreModel(string shape = "") {
        return File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Identity", $"ef-core-identity{shape}.sql"));
    }

    // Every column, constraint and index of a schema, a line each, without the histories of the migration plan.
    internal static async Task<List<string>> SchemaAsync(string database, string schema = "public") {
        return await LinesAsync(database,
            $"""
             SELECT line FROM (
                 SELECT 'column ' || table_name || '.' || column_name || ' ' || data_type || ' ' || coalesce(character_maximum_length, 0)
                        || ' null:' || is_nullable || ' identity:' || is_identity || ' ' || coalesce(identity_generation, '')
                        || ' default:' || coalesce(column_default, '') AS line, table_name
                 FROM information_schema.columns WHERE table_schema = '{schema}'
                 UNION ALL
                 SELECT 'constraint ' || t.relname || ' ' || c.conname || ' ' || pg_get_constraintdef(c.oid), t.relname
                 FROM pg_constraint c JOIN pg_class t ON t.oid = c.conrelid JOIN pg_namespace n ON n.oid = t.relnamespace
                 WHERE n.nspname = '{schema}' AND c.contype <> 'n'
                 UNION ALL
                 SELECT 'index ' || indexdef, tablename FROM pg_indexes WHERE schemaname = '{schema}'
             ) all_lines
             WHERE table_name NOT LIKE '%history' AND table_name NOT LIKE 'elarion%'
             """);
    }

    private static async Task<List<string>> LinesAsync(string database, string sql) {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var lines = new List<string>();
        while (await reader.ReadAsync(Ct)) lines.Add(reader.GetString(0));
        return lines;
    }

    internal static async Task<long> ScalarAsync(string database, string sql) {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    internal static async Task ExecuteAsync(string database, string sql) {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}

/// <summary>A user whose own column has the name a stock model gave it.</summary>
[SqlRecord("users")]
public sealed partial class NickNameUser : IdentityUser<Guid> {
    [SqlKey] public override Guid Id { get; set; }

    [SqlColumn("NickName")] public string? NickName { get; set; }
}

/// <summary>A user in a schema of its own.</summary>
[SqlRecord("auth.users")]
public sealed partial class SchemaUser : IdentityUser<Guid> {
    [SqlKey] public override Guid Id { get; set; }
}

/// <summary>A role in a schema of its own.</summary>
[SqlRecord("auth.roles")]
public sealed partial class SchemaRole : IdentityRole<Guid> {
    [SqlKey] public override Guid Id { get; set; }
}

/// <summary>The stock Identity model, with its <c>AspNet*</c> tables.</summary>
public sealed class StockIdentityContext(DbContextOptions<StockIdentityContext> options)
    : IdentityDbContext<ApplicationUser, ApplicationRole, Guid>(options);
