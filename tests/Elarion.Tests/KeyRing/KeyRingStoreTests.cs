using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Protection;
using Elarion.DataProtection.PostgreSql;
using Elarion.Settings;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Tenancy;
using Elarion.Tests.SqlTenancy;
using Elarion.WebPush;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace Elarion.Tests.KeyRing;

/// <summary>
/// The key ring in the database (spec 0100): it is read and written encrypted, shared by the nodes, and refused, with nothing
/// changed, when it does not open. Every node is a host of its own on a real PostgreSQL.
/// </summary>
[Trait("Category", "Integration")]
public sealed class KeyRingStoreTests(KeyRingFixture fixture) : IClassFixture<KeyRingFixture> {
    private readonly string _masterKey = MasterKey.Generate();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0100_FR001_FR002_AHost_KeepsItsKeyRingInTheDatabase_WithAndWithoutAddElarion(bool withAddElarion) {
        var settings = await SettingsAsync() with { WithAddElarion = withAddElarion };
        await using var first = await KeyRingNode.StartAsync(settings, Ct);
        var payload = first.Protect("secret");

        await using var second = await KeyRingNode.StartAsync(settings, Ct);

        second.Unprotect(payload).Should().Be("secret", "FR-019: the second node runs in another directory");
        first.ContentRoot.Should().NotBe(second.ContentRoot);
        (await KeyRingTable.CopiesAsync(settings.Database, Ct)).Should().ContainSingle().Which.Should().EndWith(Id(_masterKey));
        first.ShouldNotReveal(string.Empty);
        first.Logs.Warnings.Should().ContainSingle().Which.Should().Contain("Made the first key of the key ring in this database");
        second.Logs.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0100_SC001_FR019_ADumpAndTheMasterKey_RestoreEverySecret_InAnotherDirectory() {
        var settings = await SettingsAsync() with { Configure = AddWhatUsesTheKeyRing };
        string setting, cookie, publicKey, privateKey;
        ProtectedValue column;
        await using (var old = await KeyRingNode.StartAsync(settings, Ct)) {
            setting = old.Get<ISettingValueProtector>().Protect("Mail:Password", "setting");
            column = old.Get<IColumnProtector>().Protect("upstream", "column");
            cookie = old.Protect("signed in");
            var keys = await old.Get<IVapidKeyProvider>().GetAsync(Ct);
            (publicKey, privateKey) = (keys.PublicKey, keys.PrivateKey);
        }

        var restored = await fixture.RestoreDumpAsync(settings.Database, Ct);
        var check = await KeyRingCommandTests.RunAsync(settings with { Database = restored }, "check");
        await using var node = await KeyRingNode.StartAsync(settings with { Database = restored }, Ct);

        check.ExitCode.Should().Be(0, check.Error);
        check.Output.Should().Contain("The one entry opens.");
        node.Get<ISettingValueProtector>().Unprotect("Mail:Password", setting).Plaintext.Should().Be("setting");
        node.Get<IColumnProtector>().Unprotect("upstream", column).Plaintext.Should().Be("column");
        node.Unprotect(cookie).Should().Be("signed in");
        var after = await node.Get<IVapidKeyProvider>().GetAsync(Ct);
        after.PublicKey.Should().Be(publicKey);
        after.PrivateKey.Should().Be(privateKey);
        (await KeyRingTable.RowsAsync(restored, Ct)).Should().Equal(await KeyRingTable.RowsAsync(settings.Database, Ct));
    }

    [Fact]
    public async Task Spec0100_FR008_NoColumn_HoldsAnEntryInTheClear() {
        var settings = await SettingsAsync();
        await using var node = await KeyRingNode.StartAsync(settings, Ct);

        var row = (await KeyRingTable.ReadAsync(settings.Database,
            "SELECT concat_ws('|', name, master_key_id, application_name, encode(payload, 'escape')) FROM elarion_key_ring", Ct)).Single();

        row.Should().StartWith($"key-{node.Get<IKeyManager>().GetAllKeys().Single().KeyId:D}|{Id(_masterKey)}|")
            .And.NotContain("<key").And.NotContain("masterKey").And.NotContain("creationDate").And.NotContain(_masterKey);
    }

    // FR-012: the wrapper of an encryptor names its type with the assembly's version, which another version does not load.
    [Fact]
    public async Task Spec0100_FR012_WhatIsEncrypted_IsTheElementWithoutTheWrapperOfAnEncryptor() {
        var settings = await SettingsAsync();
        await using var node = await KeyRingNode.StartAsync(settings, Ct);

        var element = node.Get<IOptions<KeyManagementOptions>>().Value.XmlRepository!.GetAllElements().Single();

        element.ToString().Should().Contain("<value>").And.NotContain("encryptedSecret").And.NotContain("NullXmlDecryptor");
    }

    [Fact]
    public async Task Spec0100_FR004_AKeyMadeInsideAUnitOfWork_StaysWhenThatRollsBack() {
        var settings = await SettingsAsync() with { WithAddElarion = false };
        await using (var migrated = await KeyRingNode.StartAsync(settings, Ct)) { }

        await KeyRingTable.ExecuteAsync(settings.Database, "DELETE FROM elarion_key_ring; CREATE TABLE marks (name text)", Ct);
        // Built, not started: the first protect is the one in the unit of work.
        await using var node = KeyRingNode.Build(settings);
        string payload;
        await using (var scope = node.Services.CreateAsyncScope()) {
            await using var transaction = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync($"INSERT INTO marks (name) VALUES ('x')", Ct);
            payload = node.Protect("kept");
        }

        await using var other = await KeyRingNode.StartAsync(settings, Ct);
        other.Unprotect(payload).Should().Be("kept");
        (await KeyRingTable.ReadAsync(settings.Database, "SELECT name FROM marks", Ct)).Should().BeEmpty("the caller rolled back");
    }

    [Fact]
    public async Task Spec0100_FR005_TwoNodesThatStartAtOnce_UseOneFirstKey() {
        for (var round = 0; round < 5; round++) {
            var settings = await SettingsAsync();
            using var barrier = new Barrier(2);
            var nodes = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => {
                barrier.SignalAndWait(Ct);
                return KeyRingNode.StartAsync(settings, Ct);
            }, Ct)));

            await using var first = nodes[0];
            await using var second = nodes[1];
            (await KeyRingTable.CopiesAsync(settings.Database, Ct)).Should().ContainSingle();
            second.Unprotect(first.Protect("one")).Should().Be("one");
            first.Unprotect(second.Protect("two")).Should().Be("two");
        }
    }

    [Fact]
    public async Task Spec0100_FR005_ANodeThatReadTheEmptyKeyRingBeforeTheOtherWrote_TakesTheOthersKey() {
        var settings = await SettingsAsync();
        await using (var migrated = await KeyRingNode.StartAsync(settings, Ct)) { }

        await KeyRingTable.ExecuteAsync(settings.Database, "DELETE FROM elarion_key_ring", Ct);
        await using var slow = KeyRingNode.Build(settings);
        var repository = slow.Get<IOptions<KeyManagementOptions>>().Value.XmlRepository!;
        repository.GetAllElements().Should().BeEmpty();
        await using var fast = await KeyRingNode.StartAsync(settings, Ct);

        // What the slow node's Data Protection does next, with the key it made from what it read.
        var now = DateTimeOffset.UtcNow;
        slow.Get<IKeyManager>().CreateNewKey(now, now.AddDays(90));

        (await KeyRingTable.CopiesAsync(settings.Database, Ct)).Should().ContainSingle();
        slow.Unprotect(fast.Protect("theirs")).Should().Be("theirs");
        slow.Logs.All.Should().Contain(line => line.Contains("Another node just made key-"));
    }

    [Fact]
    public async Task Spec0100_FR006_MigrationsRegisteredAfterTheKeyRing_AreAppliedBeforeItIsLoaded() {
        var settings = await SettingsAsync() with { MigrationsFirst = false };

        await using var node = await KeyRingNode.StartAsync(settings, Ct);

        node.Unprotect(node.Protect("ready")).Should().Be("ready");
        (await KeyRingTable.CopiesAsync(settings.Database, Ct)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0100_FR007_WithoutTheTable_TheHostRefusesToStart_NamingTheMigrationStep(bool withAddElarion) {
        var settings = await SettingsAsync() with { ApplyMigrations = false, WithAddElarion = withAddElarion };

        (await KeyRingNode.RefusalAsync(settings, Ct)).Should()
            .Contain("migration step Elarion.DataProtection 1").And.Contain("db migrate");

        await using var node = KeyRingNode.Build(settings);
        FluentActions.Invoking(() => node.Protect("x")).Should().Throw<Exception>("reading fails, and no key is made elsewhere");
    }

    [Fact]
    public async Task Spec0100_FR015_FR016_AnotherMasterKey_RefusesTheStart_NamesBothIds_AndChangesNothing() {
        var settings = await SettingsAsync();
        string payload;
        await using (var node = await KeyRingNode.StartAsync(settings, Ct)) payload = node.Protect("secret");
        var before = await KeyRingTable.RowsAsync(settings.Database, Ct);
        var other = MasterKey.Generate();

        foreach (var environment in new[] { Environments.Production, Environments.Development })
            (await KeyRingNode.RefusalAsync(settings with { MasterKey = other, Environment = environment }, Ct)).Should()
                .Contain($"is encrypted under master key {Id(_masterKey)}, and this host holds {Id(other)}");

        (await KeyRingTable.RowsAsync(settings.Database, Ct)).Should().Equal(before);
        await using var again = await KeyRingNode.StartAsync(settings, Ct);
        again.Unprotect(payload).Should().Be("secret");
    }

    [Fact]
    public async Task Spec0100_FR016_WhileAnEntryDoesNotOpen_ARunningNodeWritesNothing() {
        var settings = await SettingsAsync();
        await using var node = await KeyRingNode.StartAsync(settings, Ct);
        var strangers = await SettingsAsync() with { MasterKey = MasterKey.Generate() };
        await using (await KeyRingNode.StartAsync(strangers, Ct)) {
            await CopyRowsAsync(strangers.Database, settings.Database);
        }

        var before = await KeyRingTable.RowsAsync(settings.Database, Ct);
        before.Should().HaveCount(2);
        var now = DateTimeOffset.UtcNow;

        FluentActions.Invoking(() => node.Get<IKeyManager>().CreateNewKey(now, now.AddDays(90))).Should().Throw<KeyRingException>();
        FluentActions.Invoking(() => node.Get<IKeyManager>().RevokeAllKeys(now)).Should().Throw<KeyRingException>();
        FluentActions.Invoking(() => node.Get<IKeyManager>().GetAllKeys()).Should().Throw<KeyRingException>();

        (await KeyRingTable.RowsAsync(settings.Database, Ct)).Should().Equal(before);
    }

    [Theory]
    [InlineData("UPDATE elarion_key_ring SET payload = set_byte(payload, 40, (get_byte(payload, 40) + 1) % 256)", "was changed")]
    [InlineData("UPDATE elarion_key_ring SET name = 'key-0193f3a0-0000-7000-8000-000000000001'", "was changed")]
    [InlineData("UPDATE elarion_key_ring SET application_name = 'Other'", "was changed")]
    [InlineData("UPDATE elarion_key_ring SET payload = convert_to('<key id=\"0193f3a0-0000-7000-8000-000000000001\"/>', 'UTF8')", "newer version")]
    [InlineData("UPDATE elarion_key_ring SET payload = ''", "was changed")]
    [InlineData("UPDATE elarion_key_ring SET payload = set_byte(payload, 0, 2)", "A newer version of Elarion wrote the key ring")]
    public async Task Spec0100_FR009_FR011_AnEntryThatWasChanged_OrIsOfANewerVersion_RefusesTheStart(string change, string message) {
        var settings = await SettingsAsync();
        await using (var node = await KeyRingNode.StartAsync(settings, Ct)) { }

        (await KeyRingTable.ExecuteAsync(settings.Database, change, Ct)).Should().Be(1);
        var before = await KeyRingTable.RowsAsync(settings.Database, Ct);

        (await KeyRingNode.RefusalAsync(settings, Ct)).Should().Contain(message);
        (await KeyRingTable.RowsAsync(settings.Database, Ct)).Should().Equal(before);
    }

    [Fact]
    public async Task Spec0100_FR009_FR020_AnotherApplicationName_RefusesTheStart_AndSaysWhichToSet() {
        var settings = await SettingsAsync() with { Configure = Named("Shop \"1\"") };
        await using (var node = await KeyRingNode.StartAsync(settings, Ct)) { }

        var before = await KeyRingTable.RowsAsync(settings.Database, Ct);

        foreach (var configure in new[] { null, Named("Blog") })
            (await KeyRingNode.RefusalAsync(settings with { Configure = configure }, Ct)).Should()
                .Contain("belongs to the application name \"Shop \"1\"\"").And.Contain("SetApplicationName(\"Shop \\\"1\\\"\")");

        (await KeyRingTable.RowsAsync(settings.Database, Ct)).Should().Equal(before);
    }

    [Fact]
    public async Task Spec0100_FR017_InDevelopmentWithoutAMasterKey_TheKeyRingStaysOnTheMachine_AndTheTableIsLeftAlone() {
        using var machine = new TemporaryDirectory();
        var settings = await SettingsAsync();
        // In place of the account's own directory, which a test must not write to.
        var development = settings with {
            MasterKey = null, Environment = Environments.Development,
            Configure = services => services.AddDataProtection().PersistKeysToFileSystem(machine.Info)
        };
        await using (var node = await KeyRingNode.StartAsync(development, Ct)) {
            node.Unprotect(node.Protect("local")).Should().Be("local");
            node.Logs.Warnings.Should().NotContain(line => line.Contains("Elarion:KeyRing:MasterKey"), "the table is empty");
            node.Get<IOptions<DataProtectionOptions>>().Value.ApplicationDiscriminator.Should()
                .Be(node.ContentRoot + Path.DirectorySeparatorChar, "as Data Protection sets it");
        }

        (await KeyRingTable.RowsAsync(settings.Database, Ct)).Should().BeEmpty();
        machine.Info.GetFiles("key-*.xml").Should().ContainSingle();

        await using (var production = await KeyRingNode.StartAsync(settings, Ct)) { }

        var before = await KeyRingTable.RowsAsync(settings.Database, Ct);
        await using (var node = await KeyRingNode.StartAsync(development, Ct)) {
            node.Protect("local");
            node.Logs.Warnings.Should().ContainSingle(line => line.Contains("Elarion:KeyRing:MasterKey is not set"));
        }

        (await KeyRingTable.RowsAsync(settings.Database, Ct)).Should().Equal(before);
    }

    [Fact]
    public async Task Spec0100_FR003_WithAStorePerTenant_TheKeyRingIsInTheCatalog() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        await using var host = TenantHost.Create(services => {
            services.AddLogging();
            services.AddElarionTenantStores(PostgreSqlTenantStores.On(catalog));
            services.AddElarionPostgreSqlKeyRing(configure: options => options.MasterKey = _masterKey);
        });
        await host.MigrateAsync(Ct);
        var tenant = await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);

        await using (var scope = host.Enter("acme"))
            scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>().CreateProtector("p").Protect("x");

        const string tables = "SELECT tablename::text FROM pg_tables WHERE tablename LIKE 'elarion_key_ring%'";
        (await KeyRingTable.CopiesAsync(catalog, Ct)).Should().ContainSingle();
        var store = new NpgsqlConnectionStringBuilder(catalog) { Database = tenant.Location }.ConnectionString;
        (await KeyRingTable.ReadAsync(store, tables, Ct)).Should().BeEmpty();
        await host.Stores.EraseAsync("acme", Ct);
    }

    private async Task<KeyRingNodeSettings> SettingsAsync() {
        return new KeyRingNodeSettings(await fixture.CreateDatabaseAsync(Ct)) { MasterKey = _masterKey };
    }

    private static void AddWhatUsesTheKeyRing(IServiceCollection services) {
        services.AddElarionSettingsDataProtection();
        services.AddElarionColumnProtection();
        services.AddElarionSqlWebPush(static options => options.Subject = "mailto:ops@example.com");
    }

    internal static Action<IServiceCollection> Named(string name) {
        return services => services.AddDataProtection().SetApplicationName(name);
    }

    internal static string Id(string masterKey) {
        return MasterKey.Parse(masterKey, "test").Id;
    }

    private static async Task CopyRowsAsync(string from, string to) {
        var values = await KeyRingTable.ReadAsync(from,
            "SELECT format('(%L, %L, %L, %L::bytea, %L::timestamptz)', name, master_key_id, application_name, payload, stored_at) FROM elarion_key_ring", Ct);
        await KeyRingTable.ExecuteAsync(to, $"INSERT INTO elarion_key_ring VALUES {string.Join(", ", values)}", Ct);
    }
}

internal sealed class TemporaryDirectory : IDisposable {
    public DirectoryInfo Info { get; } = Directory.CreateTempSubdirectory("elarion-key-ring-");

    public void Dispose() {
        Info.Delete(true);
    }
}
