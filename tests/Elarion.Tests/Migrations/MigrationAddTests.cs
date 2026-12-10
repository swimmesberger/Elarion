using System.Reflection;
using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// <c>migration add &lt;name&gt;</c> without <c>--from-dbcontext</c> (spec 0023, FR-018, FR-025): the empty script goes
/// into the folder the stream reads its scripts from, found as <see cref="MigrationAddFromDbContextTests"/> finds it for
/// a create script, with <c>--stream</c> and <c>--output</c> taken the same way.
/// </summary>
public sealed class MigrationAddTests : IDisposable {
    // Never connected to: the command reads the composition, not the database.
    private const string Unreachable = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none";

    private readonly string _contentRoot =
        Path.Combine(Path.GetTempPath(), "elarion_migration_add_" + Guid.CreateVersion7().ToString("N"));

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    /// <summary>The application: the assembly whose root namespace the host's <c>Migrations/</c> folder is under.</summary>
    private static string ApplicationName => typeof(MigrationAddTests).Assembly.GetName().Name!;

    /// <summary>An assembly with no embedded script: the script source of another project that holds none yet.</summary>
    private static Assembly ScriptsAssembly => typeof(MigrationOptions).Assembly;

    public void Dispose() {
        try {
            Directory.Delete(_contentRoot, true);
        }
        catch (DirectoryNotFoundException) {
            // Nothing was written.
        }
    }

    [Fact]
    public async Task WritesIntoTheHostsMigrations_WhenTheApplicationsStreamReadsItsScriptsFromThere() {
        var (exitCode, output) = await RunAsync(Services(sources: [(typeof(MigrationAddTests).Assembly, ApplicationName + ".Migrations.")]),
            "migration", "add", "AddStatusToOrders");

        exitCode.Should().Be(0, output);
        var path = Path.Combine(_contentRoot, "Migrations", "V20261210091500__add_status_to_orders.sql");
        (await File.ReadAllTextAsync(path, TestToken)).Should().Be("-- AddStatusToOrders\n");
        output.Should().Be($"Wrote {path}.{Environment.NewLine}");
    }

    [Fact]
    public async Task WritesIntoTheHostsMigrations_WithAWarning_WhenTheStreamHasNoScriptSource() {
        var (exitCode, output) = await RunAsync(Services(), "migration", "add", "first");

        exitCode.Should().Be(0, output);
        var path = Path.Combine(_contentRoot, "Migrations", "V20261210091500__first.sql");
        File.Exists(path).Should().BeTrue(output);
        output.Should().Contain($"Wrote {path}.")
            .And.Contain("warning: no script source of the application's stream reads")
            .And.Contain($"o.AddScripts(typeof(Program).Assembly, \"{ApplicationName}.Migrations.\")");
    }

    [Fact]
    public async Task WritesIntoTheProjectOfAnotherAssembly_ThatTheApplicationsStreamReadsItsScriptsFrom() {
        var host = Directory.CreateDirectory(Path.Combine(_contentRoot, "src", "Shop.Host")).FullName;
        await File.WriteAllTextAsync(Path.Combine(_contentRoot, "Shop.slnx"), "<Solution />", TestToken);
        var data = Directory.CreateDirectory(Path.Combine(_contentRoot, "src", "Shop.Data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(data, "Shop.Data.csproj"),
            $"<Project><PropertyGroup><AssemblyName>{ScriptsAssembly.GetName().Name}</AssemblyName><RootNamespace>Shop.Data</RootNamespace></PropertyGroup></Project>",
            TestToken);

        var (exitCode, output) = await RunInAsync(Services(sources: [(ScriptsAssembly, "Shop.Data.Sql.Schema.")]),
            host, "Shop.Host", "migration", "add", "add_status");

        exitCode.Should().Be(0, output);
        var path = Path.Combine(data, "Sql", "Schema", "V20261210091500__add_status.sql");
        File.Exists(path).Should().BeTrue(output);
        output.Should().Contain($"Wrote {path}.").And.NotContain("warning");
        Directory.Exists(Path.Combine(host, "Migrations")).Should().BeFalse();
    }

    [Fact]
    public async Task RefusesWithTheOutputToPass_WhenTheProjectOfTheScriptsAssemblyIsNotFound() {
        var host = Directory.CreateDirectory(Path.Combine(_contentRoot, "src", "Shop.Host")).FullName;
        await File.WriteAllTextAsync(Path.Combine(_contentRoot, "Shop.slnx"), "<Solution />", TestToken);

        var (exitCode, output) = await RunInAsync(Services(sources: [(ScriptsAssembly, "Shop.Data.Sql.")]),
            host, "Shop.Host", "migration", "add", "add_status");

        exitCode.Should().Be(2, output);
        output.Should().Contain($"{ScriptsAssembly.GetName().Name}.csproj").And.Contain("'Shop.Data.Sql.'")
            .And.Contain("Pass --output");
        Directory.EnumerateFiles(_contentRoot, "*.sql", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task WarnsWhenTheOutputIsAFolderTheStreamDoesNotRead() {
        var elsewhere = Path.Combine(_contentRoot, "Elsewhere");

        var (exitCode, output) = await RunAsync(Services(sources: [(typeof(MigrationAddTests).Assembly, ApplicationName + ".Migrations.")]),
            "migration", "add", "add_status", "--output", elsewhere);

        exitCode.Should().Be(0, output);
        var path = Path.Combine(elsewhere, "V20261210091500__add_status.sql");
        File.Exists(path).Should().BeTrue();
        output.Should().Contain($"Wrote {path}.")
            .And.Contain($"warning: the application's stream does not read {path}")
            .And.Contain($"as '{ApplicationName}.Elsewhere.V20261210091500__add_status.sql'")
            .And.Contain($"Move it to {Path.Combine(_contentRoot, "Migrations")}");
    }

    [Fact]
    public async Task WritesIntoTheFolderOfAModuleStream_AndRefusesAStreamThePlanDoesNotHave() {
        var services = Services();
        services.AddElarionMigrationStream(new MigrationStream {
            Name = "Shop", Schema = "shop",
            Scopes = [new MigrationStreamScope(typeof(MigrationAddTests).Assembly, ApplicationName + ".Modules.Shop")]
        });

        var (exitCode, output) = await RunAsync(services, "migration", "add", "add_status", "--stream", "Shop");
        var unknown = await RunAsync(services, "migration", "add", "add_status", "--stream", "Nope");

        exitCode.Should().Be(0, output);
        var path = Path.Combine(_contentRoot, "Modules", "Shop", "Migrations", "V20261210091500__add_status.sql");
        File.Exists(path).Should().BeTrue(output);
        output.Should().Contain($"Wrote {path}.").And.NotContain("warning");
        unknown.ExitCode.Should().Be(2, unknown.Output);
        unknown.Output.Should().Contain("no stream named 'Nope'").And.Contain("'Shop'");
    }

    private static ServiceCollection Services(IReadOnlyList<(Assembly Assembly, string Prefix)>? sources = null) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(Unreachable);
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            foreach (var (assembly, prefix) in sources ?? [])
                options.AddScripts(assembly, prefix);
        });
        return services;
    }

    private Task<(int ExitCode, string Output)> RunAsync(IServiceCollection services, params string[] args) {
        return RunInAsync(services, _contentRoot, ApplicationName, args);
    }

    private static async Task<(int ExitCode, string Output)> RunInAsync(IServiceCollection services, string contentRoot,
        string applicationName, params string[] args) {
        var output = new StringWriter();
        var environment = new CommandHostEnvironment { ApplicationName = applicationName, ContentRootPath = contentRoot };
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 9, 15, 0, TimeSpan.Zero));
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
