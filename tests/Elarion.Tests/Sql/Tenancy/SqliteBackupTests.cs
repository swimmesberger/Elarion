using System.Formats.Tar;
using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// The backup of an application on SQLite as one archive (ADR-0327, point 7): the application's file and every tenant's, taken while
/// they are written to, and put back whole, elsewhere, or for one tenant.
/// </summary>
public sealed class SqliteBackupTests : IDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateTempSubdirectory("elarion_backup_").FullName;

    private string Archive => Path.Combine(_root, "backup.tar");

    private static string StoreFile(string root, string tenant) => Path.Combine(root, "tenants", tenant + ".db");

    private static Action<IServiceCollection> Stores(string root) {
        var application = new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "app.db"), Pooling = false }.ConnectionString;
        return services => services.AddElarionTenantStores(SqliteTenantStores.In(application, Path.Combine(root, "tenants")));
    }

    private static TenantHost Host(string root, bool newer = false) => TenantHost.Create(Stores(root), newer);

    private async Task ProvisionAsync(params string[] tenants) {
        await using var host = Host(_root);
        await host.MigrateAsync(Ct);
        foreach (var tenant in tenants) await host.Stores.ProvisionAsync(tenant, cancellationToken: Ct);
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(IServiceCollection services, params string[] arguments) {
        var command = services.Select(descriptor => descriptor.ImplementationInstance).OfType<IElarionCommand>()
            .Single(command => command.Groups.Contains("backup"));
        var output = new StringWriter();
        var exitCode = await command.RunAsync(new ElarionCommandContext {
            Services = services, Configuration = new ConfigurationBuilder().Build(), Environment = new Elarion.Tests.Jobs.JobStatusCommandTests.CommandEnvironment(),
            Arguments = ["backup", .. arguments], Output = output
        }, Ct);
        return (exitCode, output.ToString());
    }

    private Task<(int ExitCode, string Output)> RunAsync(params string[] arguments) {
        return RunAsync(TenantHost.Register(Stores(_root)), arguments);
    }

    private static async Task<object?> QueryAsync(string file, string sql) {
        await using var connection = new SqliteConnection($"Data Source={file};Pooling=False");
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(Ct);
    }

    [Fact]
    public async Task ARestoreInAnotherPlace_ServesEveryTenantWithItsData() {
        await ProvisionAsync("acme", "globex");
        await using (var host = Host(_root)) await host.AddContactAsync("acme", "wile", Ct);

        var created = await RunAsync("create", Archive);
        created.ExitCode.Should().Be(0, created.Output);
        created.Output.Should().Contain("the application's database and 2 stores");

        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        var restored = await RunAsync(TenantHost.Register(Stores(elsewhere)), "restore", Archive);
        restored.ExitCode.Should().Be(0, restored.Output);
        // Not the old files: the catalog names no directory.
        Directory.Delete(Path.Combine(_root, "tenants"), recursive: true);

        await using var moved = Host(elsewhere);
        (await moved.ContactsAsync("acme", Ct)).Should().Equal("owner", "wile");
        (await moved.ContactsAsync("globex", Ct)).Should().Equal("owner");
        Directory.EnumerateFileSystemEntries(elsewhere, "*", SearchOption.AllDirectories).Select(Path.GetFileName)
            .Should().BeEquivalentTo("app.db", "tenants", "acme.db", "globex.db");
    }

    [Fact]
    public async Task ARestoreOfAll_GoesBackToTheBackup_AndKeepsWhatItReplaced() {
        await ProvisionAsync("acme");
        (await RunAsync("create", Archive)).ExitCode.Should().Be(0);
        await using (var host = Host(_root)) {
            await host.AddContactAsync("acme", "late", Ct);
            await host.Stores.ProvisionAsync("newer", cancellationToken: Ct);
        }

        var (exitCode, output) = await RunAsync("restore", Archive);

        exitCode.Should().Be(0, output);
        await using (var host = Host(_root)) {
            (await host.ContactsAsync("acme", Ct)).Should().Equal("owner");
            (await host.Catalog.ListAsync(cancellationToken: Ct)).Select(tenant => tenant.TenantId).Should().Equal("acme");
        }

        File.Exists(StoreFile(_root, "newer")).Should().BeFalse("the restored catalog knows no such tenant");
        var kept = Directory.GetDirectories(Path.Combine(_root, "tenants"), "before-restore-*").Should().ContainSingle().Subject;
        Directory.GetFiles(kept).Select(Path.GetFileName).Should().BeEquivalentTo("acme.db", "newer.db");
        (await QueryAsync(Path.Combine(kept, "acme.db"), "SELECT count(*) FROM contacts WHERE id = 'late'")).Should().Be(1L);
        output.Should().Contain(kept);
    }

    [Fact]
    public async Task ARestoreOfOneTenant_LeavesTheOthers_AndRunsTheStepsItHadNotSeen() {
        await ProvisionAsync("acme", "globex");
        (await RunAsync("create", Archive)).ExitCode.Should().Be(0);
        await using (var host = Host(_root, newer: true)) {
            await host.MigrateAsync(Ct);
            await host.AddContactAsync("acme", "late", Ct);
            await host.AddContactAsync("globex", "late", Ct);
        }

        var (exitCode, output) = await RunAsync(TenantHost.Register(Stores(_root), newer: true), "restore", Archive, "--store", "acme");

        exitCode.Should().Be(0, output);
        output.Should().Contain("Restored the store 'acme'").And.Contain("Applied 1 migration step(s)");
        await using var after = Host(_root, newer: true);
        (await after.ContactsAsync("acme", Ct)).Should().Equal("owner");
        (await after.ContactsAsync("globex", Ct)).Should().Equal("late", "owner");
        (await QueryAsync(StoreFile(_root, "acme"), "SELECT count(email) FROM contacts")).Should().Be(0L);
    }

    [Fact]
    public async Task ABackupUnderWrites_HoldsAConsistentCopy_InTheJournalModeOfTheFile() {
        await ProvisionAsync("acme");
        var file = StoreFile(_root, "acme");
        await QueryAsync(file, "PRAGMA journal_mode = WAL");
        // Every transaction keeps the two tables equal.
        await QueryAsync(file, "CREATE TABLE a (n INTEGER, filler BLOB); CREATE TABLE b (n INTEGER, filler BLOB)");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var written = new TaskCompletionSource();
        var writer = Task.Run(() => {
            using var connection = new SqliteConnection($"Data Source={file};Pooling=False");
            connection.Open();
            using (var fast = connection.CreateCommand()) {
                fast.CommandText = "PRAGMA synchronous = OFF";
                fast.ExecuteNonQuery();
            }

            for (var n = 0; !stop.IsCancellationRequested; n++) {
                using var transaction = connection.BeginTransaction();
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO a VALUES ($n, zeroblob(4000)); INSERT INTO b VALUES ($n, zeroblob(4000))";
                command.Parameters.AddWithValue("$n", n);
                command.ExecuteNonQuery();
                transaction.Commit();
                if (n == 50) written.SetResult();
            }
        }, Ct);
        (int ExitCode, string Output) created;
        try {
            await written.Task.WaitAsync(TimeSpan.FromMinutes(2), Ct);
            created = await RunAsync("create", Archive);
        }
        finally {
            await stop.CancelAsync();
            await writer;
        }

        created.ExitCode.Should().Be(0, created.Output);
        (await RunAsync("restore", Archive)).ExitCode.Should().Be(0);
        (await QueryAsync(file, "SELECT count(*) > 50 AND count(*) = (SELECT count(*) FROM b) FROM a")).Should().Be(1L);
        (await QueryAsync(file, "PRAGMA journal_mode")).Should().Be("wal");
    }

    [Fact]
    public async Task ARestoreWhileTheApplicationHasTheFileOpen_IsRefusedAndChangesNothing() {
        await ProvisionAsync("acme");
        (await RunAsync("create", Archive)).ExitCode.Should().Be(0);
        var file = StoreFile(_root, "acme");
        await QueryAsync(file, "PRAGMA journal_mode = WAL");
        await using (var running = new SqliteConnection($"Data Source={file};Pooling=False")) {
            await running.OpenAsync(Ct);
            await using var command = running.CreateCommand();
            command.CommandText = "SELECT count(*) FROM contacts";
            await command.ExecuteScalarAsync(Ct);

            var (exitCode, output) = await RunAsync("restore", Archive);

            exitCode.Should().Be(1);
            output.Should().Contain("is in use. Stop the application");
        }

        Directory.GetDirectories(Path.Combine(_root, "tenants")).Should().BeEmpty();
        (await RunAsync("restore", Archive)).ExitCode.Should().Be(0, "nobody has it open any more");
    }

    [Fact]
    public async Task AnArchiveThatWasCutOff_IsRefusedAndChangesNothing() {
        await ProvisionAsync("acme", "globex");
        (await RunAsync("create", Archive)).ExitCode.Should().Be(0);
        var whole = await File.ReadAllBytesAsync(Archive, Ct);
        foreach (var share in new[] { 0.3, 0.6, 0.9 }) {
            await File.WriteAllBytesAsync(Archive, whole[..(int)(whole.Length * share)], Ct);

            var (exitCode, output) = await RunAsync("restore", Archive);

            exitCode.Should().Be(1, output);
            output.Should().Contain("cut off");
        }

        await using var host = Host(_root);
        (await host.ContactsAsync("acme", Ct)).Should().Equal("owner");
        Directory.GetFileSystemEntries(Path.Combine(_root, "tenants")).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("stores/../../evil.db")]
    [InlineData("/tmp/evil.db")]
    [InlineData("readme.txt")]
    public async Task AnArchiveOfSomethingElse_IsRefused(string entry) {
        await ProvisionAsync("acme");
        await using (var writer = new TarWriter(File.Create(Archive), TarEntryFormat.Pax, leaveOpen: false))
            await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, entry) { DataStream = new MemoryStream([1, 2, 3]) }, Ct);

        var (exitCode, output) = await RunAsync("restore", Archive);

        exitCode.Should().Be(1);
        output.Should().Contain("no backup of an Elarion application");
    }

    [Fact]
    public async Task OneTenantThatTheCatalogOrTheArchiveDoesNotHave_IsRefused() {
        await ProvisionAsync("acme");
        (await RunAsync("create", Archive)).ExitCode.Should().Be(0);
        await using (var host = Host(_root)) {
            await host.Stores.ProvisionAsync("newer", cancellationToken: Ct);
            await host.Stores.EraseAsync("acme", Ct);
        }

        (await RunAsync("restore", Archive, "--store", "nobody")).ExitCode.Should().Be(1);
        (await RunAsync("restore", Archive, "--store", "acme")).Output.Should().Contain("erased");
        (await RunAsync("restore", Archive, "--store", "newer")).Output.Should().Contain("holds no store 'newer'");
        File.Exists(StoreFile(_root, "acme")).Should().BeFalse("an erased tenant does not come back alone");
    }

    [Fact]
    public async Task CreateLeavesAnExistingFileAlone_AndEveryCommandNeedsAFile() {
        await ProvisionAsync("acme");
        await File.WriteAllTextAsync(Archive, "mine", Ct);

        (await RunAsync("create", Archive)).ExitCode.Should().Be(1);
        (await File.ReadAllTextAsync(Archive, Ct)).Should().Be("mine");
        (await RunAsync("create")).ExitCode.Should().Be(2);
        (await RunAsync("restore", Archive, "--all")).ExitCode.Should().Be(2);
        (await RunAsync("restore", Path.Combine(_root, "none.tar"))).ExitCode.Should().Be(1);
    }

    [Fact]
    public async Task AnApplicationWithoutTenants_IsBackedUpAndRestoredTheSameWay() {
        var file = Path.Combine(_root, "app.db");
        await QueryAsync(file, "CREATE TABLE notes (text TEXT); INSERT INTO notes VALUES ('kept')");
        // Any other file beside it is not the application's.
        await QueryAsync(Path.Combine(_root, "other.db"), "CREATE TABLE t (n)");
        var services = new ServiceCollection().AddElarionSqlite($"Data Source={file};Pooling=False");
        await using var provider = services.BuildServiceProvider();
        using var archive = new MemoryStream();

        (await provider.GetRequiredService<ISqliteBackup>().CreateAsync(archive, Ct)).Stores.Should().BeEmpty();
        await File.WriteAllBytesAsync(Archive, archive.ToArray(), Ct);
        await QueryAsync(file, "DELETE FROM notes");
        var (exitCode, output) = await RunAsync(services, "restore", Archive);

        exitCode.Should().Be(0, output);
        (await QueryAsync(file, "SELECT text FROM notes")).Should().Be("kept");
        File.Exists(Path.Combine(_root, "other.db")).Should().BeTrue();
        (await RunAsync(services, "restore", Archive, "--store", "acme")).Output.Should().Contain("has one store");
    }

    [Fact]
    public async Task ADatabaseInMemory_IsRefusedByName() {
        var services = new ServiceCollection().AddElarionSqlite("Data Source=:memory:");

        var (exitCode, output) = await RunAsync(services, "create", Archive);

        exitCode.Should().Be(1);
        output.Should().Contain("names by its path");
        File.Exists(Archive).Should().BeFalse();
        File.Exists(Archive + ".partial").Should().BeFalse();
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }
}
