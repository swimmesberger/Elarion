using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using AwesomeAssertions;
using Elarion.DataProtection.PostgreSql;
using Elarion.Hosting;
using Elarion.Testing;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.Devices;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Testing;

/// <summary>
/// Specs 0116 and 0118 with a host in a process of its own: <c>Elarion.AotHost</c> as it was built with these tests, or the
/// published Native AOT executable that <c>ELARION_AOT_HOST</c> names.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ElarionHostProcessTests : IDisposable {
    // The host has a vector column, and the default image has no pgvector. The smoke test of the host runs on this one too.
    private static readonly PostgreSqlTestServer Server = new(new PostgreSqlTestServerOptions { Image = "timescale/timescaledb:latest-pg17" });

    private readonly TestIdentityProxy _proxy = new();
    private readonly DeviceBuild _build = new();
    private readonly string _masterKey = MasterKey.Generate();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() {
        _proxy.Dispose();
        _build.Dispose();
    }

    [Fact]
    public async Task AHost_Starts_AnswersItsOperations_AndRunsItsCommands() {
        await using var database = await DatabaseAsync();
        await using var host = ElarionHostProcess.Start(Options(database.Database.ConnectionString) with { RunAlone = IsPublished });
        await host.WaitForHealthAsync(Ct);

        (await host.Client.CallOperationAsync("accounts.whoAmI", cancellationToken: Ct)).Status
            .Should().Be(HttpStatusCode.Unauthorized);
        _proxy.SignIn(host.Client, new TestIdentity { Subject = "ada", Roles = ["member"] });
        var (status, caller) = await host.Client.CallOperationAsync("accounts.whoAmI", cancellationToken: Ct);
        status.Should().Be(HttpStatusCode.OK, host.Log);
        caller.GetProperty("userId").GetString().Should().Be("ada");
        var token = await host.Client.CallOperationAsync("accounts.createToken", new { Name = "Laptop" }, Ct);
        token.Body.GetProperty("secret").GetString().Should().NotBeEmpty();

        var health = await host.RunCommandAsync(["health"], Ct);
        health.Should().Be(new ElarionHostCommandResult { ExitCode = 0, Output = "Healthy" + Environment.NewLine, Error = "" });
        var statusOfDatabase = await host.RunCommandAsync(["db", "status"], Ct);
        statusOfDatabase.ExitCode.Should().Be(0, statusOfDatabase.Error);
        statusOfDatabase.Output.Should().NotBeEmpty();
    }

    [Fact]
    public async Task AnIdentityTheHostMustNotTrust_IsRefused() {
        await using var database = await DatabaseAsync();
        await using var host = ElarionHostProcess.Start(Options(database.Database.ConnectionString));
        await host.WaitForHealthAsync(Ct);
        var ada = new TestIdentity { Subject = "ada", Roles = ["member"] };

        (await StatusAsync(ada)).Should().Be(HttpStatusCode.OK);
        (await StatusAsync(ada with { ValidFor = TimeSpan.FromHours(-1) })).Should().Be(HttpStatusCode.Unauthorized);
        (await StatusAsync(ada with { IsForAnotherApplication = true })).Should().Be(HttpStatusCode.Unauthorized);
        (await StatusAsync(ada with { IsSignedWithAnotherKey = true })).Should().Be(HttpStatusCode.Unauthorized);

        async Task<HttpStatusCode> StatusAsync(TestIdentity identity) {
            _proxy.SignIn(host.Client, identity);
            return (await host.Client.CallOperationAsync("accounts.whoAmI", cancellationToken: Ct)).Status;
        }
    }

    [Fact]
    public async Task ADatabaseThatComesLater_IsWaitedFor_AndItsLossIsTheHostsHealth() {
        await using var database = await DatabaseAsync();
        await using var relay = new PostgreSqlTestRelay(database.Database.ConnectionString);
        relay.Cut();
        await using var host = ElarionHostProcess.Start(Options(relay.ConnectionString));

        await host.WaitForLogAsync("Waiting for the database: ", Ct);
        (await host.RunCommandAsync(["health"], Ct)).ExitCode.Should().Be(1, "nothing listens yet");
        relay.Restore();
        await host.WaitForHealthAsync(Ct);
        host.Log.Should().Contain("The database answers after").And.NotContain("Password=");
        (await TablesAsync(database)).Should().BePositive("the migrations ran after the wait");

        relay.Cut();
        await host.WaitForHealthAsync(HttpStatusCode.ServiceUnavailable, Ct);
        await host.WaitForLogAsync("elarion.database", Ct);
        (await host.RunCommandAsync(["health"], Ct)).ExitCode.Should().Be(1);
        relay.Restore();
        await host.WaitForHealthAsync(Ct);

        relay.Freeze();
        var took = Stopwatch.StartNew();
        await host.WaitForHealthAsync(HttpStatusCode.ServiceUnavailable, Ct);
        took.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        relay.Restore();
        await host.WaitForHealthAsync(Ct);
    }

    [Fact]
    public async Task ADatabaseThatRefuses_EndsTheHost_AndTheTestSeesTheLog() {
        await using var database = await DatabaseAsync();
        var unknown = new NpgsqlConnectionStringBuilder(database.Database.ConnectionString) { Database = "not_there" };
        await using var host = ElarionHostProcess.Start(Options(unknown.ConnectionString));

        var act = () => host.WaitForHealthAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("The server ended with").And.Contain("3D000");
        (await host.WaitForExitAsync(Ct)).Should().NotBe(0);
        host.Log.Should().NotContain("Waiting for the database");
    }

    [Fact]
    public async Task ABuildTimeExport_DoesNotWait() {
        var options = Options("Host=127.0.0.1;Port=1;Timeout=2");
        await using var host = ElarionHostProcess.Start(options with {
            Settings = new Dictionary<string, string?>(options.Settings) { [BuildTimeExport.EnvironmentVariable] = "true" }
        });

        (await host.WaitForExitAsync(Ct)).Should().NotBe(0, "the migrations need the database at once");
        host.Log.Should().NotContain("Waiting for the database");
    }

    [Fact]
    public async Task ACommand_RunsWithoutAServer_AndSettingsMayBeTakenAway() {
        var options = Options(null);
        options.Settings.Should().Contain("ConnectionStrings:Default", null, "a developer's own must not reach the test");

        var result = await ElarionHostProcess.RunAsync(options, ["db", "status"], Ct);

        result.ExitCode.Should().NotBe(0);
        (result.Output + result.Error).Should().NotBeEmpty();
    }

    [Fact]
    public async Task Disposing_EndsTheServer_AndRemovesItsFolder() {
        await using var database = await DatabaseAsync();
        var before = Directory.GetDirectories(Path.GetTempPath(), "elarion-host-*");
        var host = ElarionHostProcess.Start(Options(database.Database.ConnectionString) with { RunAlone = true });
        var folder = Directory.GetDirectories(Path.GetTempPath(), "elarion-host-*").Except(before).ToList();
        folder.Should().NotBeEmpty();
        var address = host.Address;

        await host.DisposeAsync();
        await host.DisposeAsync();

        folder.Should().Contain(path => !Directory.Exists(path));
        using var client = new HttpClient();
        var act = () => client.GetAsync(address, Ct);
        await act.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public void AnExecutableThatIsNotThere_IsNamed() {
        var act = () => ElarionHostProcess.Start(new ElarionHostProcessOptions { Executable = "Not.There" });

        act.Should().Throw<FileNotFoundException>().WithMessage("*Not.There*Reference the host's project*");
    }

    [Fact]
    public async Task ServersThatRunTogether_HaveAddressesOfTheirOwn() {
        var hosts = Enumerable.Range(0, 5).Select(_ => ElarionHostProcess.Start(Options("Host=127.0.0.1;Port=1"))).ToList();
        try {
            hosts.Select(static host => host.Address.Port).Should().OnlyHaveUniqueItems();
        }
        finally {
            await Task.WhenAll(hosts.Select(static host => host.DisposeAsync().AsTask()));
        }
    }

    private static string? Published => Environment.GetEnvironmentVariable("ELARION_AOT_HOST") is { Length: > 0 } path ? path : null;

    private static bool IsPublished => Published is not null;

    // From the folder of these tests, tests/Elarion.Tests/bin/{configuration}/{framework}, to the host's own.
    private static string Built {
        get {
            var framework = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
            return Path.Combine("..", "..", "..", "..", "Elarion.AotHost", "bin", framework.Parent!.Name, framework.Name, "Elarion.AotHost");
        }
    }

    private ElarionHostProcessOptions Options(string? connectionString) {
        return new ElarionHostProcessOptions {
            Executable = Published ?? Built,
            Settings = new Dictionary<string, string?>(_proxy.Settings) {
                ["ConnectionStrings:Default"] = connectionString, ["AppPasswords:SecretPrefix"] = "test_",
                ["DeviceUpdates:PublicKey"] = _build.PublicKey, ["Elarion:KeyRing:MasterKey"] = _masterKey,
                ["Elarion:Mail:Service"] = "Capture",
                ["Elarion:WebhookReceivers:shop:Secrets"] = "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            }
        };
    }

    private static async Task<TestDatabaseLease> DatabaseAsync() {
        try {
            var lease = await Server.LeaseAsync("host-process", Ct);
            lease.Discard();
            return lease;
        }
        catch (TestDatabaseUnavailableException unavailable) {
            Assert.Skip(unavailable.Message);
            throw;
        }
    }

    private static async Task<long> TablesAsync(TestDatabaseLease database) {
        await using var source = NpgsqlDataSource.Create(database.Database.ConnectionString);
        await using var command = source.CreateCommand("SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public'");
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }
}
