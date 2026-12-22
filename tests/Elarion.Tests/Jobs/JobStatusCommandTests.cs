using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// <c>jobs status</c> (spec 0082, FR-017 to FR-021, the scenario "A deployment checks the stored jobs first"): it lists
/// each queue with its counts, its oldest overdue job and its pause, and the schedules; it names every stored job name and
/// schedule the build does not know, and exits with 1 only when a job of such a name waits or runs; <c>--json</c> writes
/// the same as one document; it reads only and starts no worker; and a store whose job tables are missing says so in one
/// sentence. Each test runs the command the job store registered, over the host's registrations, as the command line does.
/// </summary>
public abstract class JobStatusCommandTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private const string Removed = "reports.build";
    private const string Note = "payment provider maintenance";

    // PostgreSQL keeps microseconds: the times of the stored jobs are whole seconds.
    private static readonly DateTimeOffset LongAgo = new(2026, 6, 1, 14, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Future = new(DateTime.UtcNow.Year + 1, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // A deployment checks the stored jobs first (P2)

    [Fact]
    public async Task Spec0082_FR018_AnUnknownNameWithThreeWaitingJobs_IsNamedWithItsCounts_AndTheExitCodeIs1() {
        var (host, services) = await CommandHostAsync();
        await StoreAsync(host, "default", "waiting", LongAgo, count: 3, name: Removed);

        var (exitCode, output, error) = await RunAsync(services, "status");

        exitCode.Should().Be(1, output);
        error.Should().BeEmpty();
        output.Should().MatchRegex(@"(?m)^unknown job\s+waiting\s+running\s+succeeded\s+failed\s+interrupted\s+cancelled\s+superseded$");
        output.Should().MatchRegex(@"(?m)^reports\.build\s+3\s+0\s+0\s+0\s+0\s+0\s+0$", "the name with its jobs by state");
        output.Should().Contain($"Jobs of 1 name this build does not know wait or run: {Removed}.");
    }

    [Fact]
    public async Task Spec0082_FR017_WhenEveryWaitingJobsNameIsKnown_ItListsEachQueueAndSchedule_AndTheExitCodeIs0() {
        var (host, services) = await CommandHostAsync(static services =>
            ScheduleStoreTests.AddScheduled<ScheduledJob>(services, "test.scheduled",
                new JobSchedule { Every = "1h", CreateCommand = static () => new ScheduledJob() }));
        await StoreAsync(host, "default", "waiting", LongAgo, count: 3);
        await StoreAsync(host, "default", "waiting", Future, count: 2);
        await StoreAsync(host, "default", "running", LongAgo.AddMinutes(-5), count: 1);
        await StoreAsync(host, "default", "failed", LongAgo.AddMinutes(-10), count: 4);
        await StoreAsync(host, "default", "interrupted", LongAgo.AddMinutes(-20), count: 2);
        await StoreAsync(host, "default", "succeeded", LongAgo.AddMinutes(-30), count: 7);
        await StoreAsync(host, "mail", "waiting", Future, count: 1);
        await using (var scope = host.CreateScope())
            await scope.Get<IJobs>().CancelAsync((await host.EnqueueAsync(new ReportJob(Tag()))).Id, Ct);
        await PauseQueueAsync(host, "reports", Note);

        var (exitCode, output, _) = await RunAsync(services, "status");

        exitCode.Should().Be(0, output);
        output.Should().MatchRegex(@"(?m)^queue\s+waiting\s+running\s+failed\s+interrupted\s+oldest overdue\s+paused\s+held$");
        output.Should().MatchRegex(@"(?m)^default\s+5\s+1\s+4\s+2\s+2026-06-01 14:00:00Z\s+-\s+-$",
            "a succeeded job counts in none, and only a waiting job that is due is overdue");
        output.Should().MatchRegex(@"(?m)^mail\s+1\s+0\s+0\s+0\s+-\s+-\s+-$");
        output.Should().MatchRegex($@"(?m)^reports\s+0\s+0\s+0\s+0\s+-\s+since \d{{4}}-\d\d-\d\d \d\d:\d\d:\d\dZ \({Note}\)\s+-$");
        output.Should().MatchRegex(@"(?m)^test\.scheduled\s+\d{4}-\d\d-\d\d \d\d:\d\d:\d\dZ\s+-$", "the schedule with its next time");
        output.Should().Contain("Every stored job name and schedule is known to this build.");
    }

    [Fact]
    public async Task Spec0092_FR028_AHeldQueue_IsShownWithTheEndAndTheReasonOfItsHold() {
        var (host, services) = await CommandHostAsync();
        var until = new DateTimeOffset(DateTime.UtcNow.Year + 1, 1, 1, 6, 0, 0, TimeSpan.Zero);
        await host.ExecuteAsync(
            $"INSERT INTO elarion_job_queue_holds (queue, held_until, reason) VALUES ({"reports"}, {until}, {"The service is busy."})");

        var text = await RunAsync(services, "status");
        var json = await RunAsync(services, "status", "--json");

        text.ExitCode.Should().Be(0, "a hold ends by itself: " + text.Output);
        text.Output.Should().MatchRegex($@"(?m)^reports\s.*until {until.Year}-01-01 06:00:00Z \(The service is busy\.\)$");
        using var document = JsonDocument.Parse(json.Output);
        var reports = document.RootElement.GetProperty("stores")[0].GetProperty("queues").EnumerateArray()
            .Single(static queue => queue.GetProperty("name").GetString() == "reports");
        reports.GetProperty("heldUntil").GetDateTimeOffset().Should().Be(until);
        reports.GetProperty("holdReason").GetString().Should().Be("The service is busy.");
    }

    [Fact]
    public async Task Spec0082_FR018_EndedJobsOfAnUnknownName_AreListed_AndTheExitCodeIs0() {
        var (host, services) = await CommandHostAsync();
        await StoreAsync(host, "default", "succeeded", LongAgo, count: 5, name: Removed);
        await StoreAsync(host, "default", "failed", LongAgo, count: 2, name: Removed);
        await StoreAsync(host, "default", "cancelled", LongAgo, count: 1, name: Removed);

        var (exitCode, output, _) = await RunAsync(services, "status");

        exitCode.Should().Be(0, output);
        output.Should().MatchRegex(@"(?m)^reports\.build\s+0\s+0\s+5\s+2\s+0\s+1\s+0$");
        output.Should().Contain("1 name this build does not know has only ended jobs");
        output.Should().MatchRegex(@"(?m)^default\s+0\s+0\s+2\s+0\s+-\s+-\s+-$", "the failed jobs of the queue are counted");
    }

    [Fact]
    public async Task Spec0082_FR018_AFormerNameAJobOfTheBuildDeclaresAsAnAlias_IsKnown() {
        var (host, services) = await CommandHostAsync();
        await StoreAsync(host, "default", "waiting", LongAgo, count: 2, name: "test.plain-former");

        var (exitCode, output, _) = await RunAsync(services, "status");

        exitCode.Should().Be(0, output);
        output.Should().NotContain("unknown job").And.NotContain("test.plain-former");
        output.Should().MatchRegex(@"(?m)^default\s+2\s+0\s+0\s+0\s+2026-06-01 14:00:00Z\s+-\s+-$");
    }

    [Fact]
    public async Task Spec0082_FR018_AStoredScheduleTheBuildDoesNotKnow_IsListed_AndDoesNotFailTheCommand() {
        var (host, services) = await CommandHostAsync();
        await host.ExecuteAsync(
            $"""
             INSERT INTO elarion_job_schedules (name, handled_until, last_job_id, paused_on_utc, pause_note, renamed_to)
             VALUES ({"reports.nightly"}, {LongAgo}, NULL, {LongAgo}, {Note}, NULL)
             """);

        var (exitCode, output, _) = await RunAsync(services, "status");

        exitCode.Should().Be(0, output);
        output.Should().MatchRegex($@"(?m)^reports\.nightly\s+-\s+since 2026-06-01 14:00:00Z \({Note}\)$");
        output.Should().Contain("1 stored schedule this build does not know enqueues nothing");
    }

    [Fact]
    public async Task Spec0082_FR019_Json_IsOneJsonDocumentOnTheOutput_WithTheSameContent() {
        var (host, services) = await CommandHostAsync();
        await StoreAsync(host, "default", "waiting", LongAgo, count: 3, name: Removed);
        await StoreAsync(host, "default", "failed", LongAgo, count: 1);
        await PauseQueueAsync(host, "reports", Note);

        var (exitCode, output, error) = await RunAsync(services, "status", "--json");

        exitCode.Should().Be(1, output);
        error.Should().BeEmpty();
        using var document = JsonDocument.Parse(output);
        var root = document.RootElement;
        root.GetProperty("unknownJobsWaitOrRun").GetBoolean().Should().BeTrue();
        root.GetProperty("storesWithProblems").GetBoolean().Should().BeFalse();
        var store = root.GetProperty("stores").EnumerateArray().Should().ContainSingle().Subject;
        store.GetProperty("kind").GetString().Should().Be("Database", "enums by name");
        store.GetProperty("tenantId").ValueKind.Should().Be(JsonValueKind.Null);
        store.GetProperty("problem").ValueKind.Should().Be(JsonValueKind.Null);
        var queues = store.GetProperty("queues").EnumerateArray().ToDictionary(static queue => queue.GetProperty("name").GetString()!);
        queues["default"].GetProperty("waiting").GetInt64().Should().Be(3);
        queues["default"].GetProperty("failed").GetInt64().Should().Be(1);
        queues["default"].GetProperty("oldestOverdueAt").GetDateTimeOffset().Should().Be(LongAgo);
        queues["reports"].GetProperty("pauseNote").GetString().Should().Be(Note);
        var unknown = store.GetProperty("unknownJobs").EnumerateArray().Should().ContainSingle().Subject;
        unknown.GetProperty("name").GetString().Should().Be(Removed);
        unknown.GetProperty("jobs").GetProperty("waiting").GetInt64().Should().Be(3);
        unknown.GetProperty("jobs").GetProperty("succeeded").GetInt64().Should().Be(0);
        store.GetProperty("unknownSchedules").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Spec0082_FR021_TheCommand_ChangesNothing_AndStartsNoWorker() {
        var (host, services) = await CommandHostAsync(static services =>
            ScheduleStoreTests.AddScheduled<ScheduledJob>(services, "test.scheduled",
                new JobSchedule { Every = "1m", CreateCommand = static () => new ScheduledJob() }));
        var due = await host.EnqueueAsync(new PlainJob(Tag()));
        var before = await SnapshotAsync(host);

        var (exitCode, output, _) = await RunAsync(services, "status");

        exitCode.Should().Be(0, output);
        output.Should().MatchRegex(@"(?m)^default\s+1\s+0\s+0\s+0\s+\d{4}");
        (await host.GetAsync(due.Id)).State.Should().Be(JobState.Waiting, "no worker started to claim the due job");
        (await SnapshotAsync(host)).Should().Be(before,
            "no worker registered, no schedule row was created, no job changed");
        before.Workers.Should().Be(0);
        before.Schedules.Should().Be(0, "the schedule step, which creates a schedule's row, did not run");
    }

    [Fact]
    public async Task Spec0082_FR021_WhenTheJobTablesAreMissing_ItSaysSoInOneSentence_AndExitsWith1() {
        var (host, services) = await CommandHostAsync();
        // As on a database the job stream never ran on; the once-keys first, whose key refers to the jobs.
        await host.ExecuteAsync($"DROP TABLE elarion_job_once");
        await host.ExecuteAsync($"DROP TABLE elarion_job_queue_pauses");
        await host.ExecuteAsync($"DROP TABLE elarion_jobs");
        await host.ExecuteAsync($"DROP TABLE elarion_jobs_schema_history");

        var text = await RunAsync(services, "status");
        var json = await RunAsync(services, "status", "--json");

        text.ExitCode.Should().Be(1, text.Output);
        text.Output.Trim().Should().MatchRegex(
            @"^The job tables are missing or behind this build: \d+ step\(s\) of the stream 'Elarion\.Jobs' are pending \([^)]+\)\. Run 'db migrate' first\.$");
        json.ExitCode.Should().Be(1);
        using var document = JsonDocument.Parse(json.Output);
        document.RootElement.GetProperty("storesWithProblems").GetBoolean().Should().BeTrue();
        document.RootElement.GetProperty("stores")[0].GetProperty("problem").GetString().Should().StartWith("The job tables are missing");
        json.Error.Should().Contain("Run 'db migrate' first.", "a diagnostic of a JSON run goes to standard error");
    }

    [Fact]
    public async Task Spec0082_FR038_OnAStoreBeforeTheColumnsOfProgressAndState_ItStillAnswers() {
        var (host, services) = await CommandHostAsync();
        await host.EnqueueAsync(new PlainJob(Tag()));
        // As a database the sixth step of the job stream has not reached: nothing the command reads needs those columns.
        await host.ExecuteAsync($"ALTER TABLE elarion_jobs DROP COLUMN progress_percent");
        await host.ExecuteAsync($"ALTER TABLE elarion_jobs DROP COLUMN progress_text");
        await host.ExecuteAsync($"ALTER TABLE elarion_jobs DROP COLUMN progress_on_utc");
        await host.ExecuteAsync($"ALTER TABLE elarion_jobs DROP COLUMN saved_state");

        var (exitCode, output, _) = await RunAsync(services, "status");

        exitCode.Should().Be(0, output);
        output.Should().MatchRegex(@"(?m)^default\s+1\s+0\s+0\s+0\s+\d{4}");
    }

    [Fact]
    public async Task Spec0082_FR017_AnEmptyStore_SaysThatNothingWaits() {
        var (_, services) = await CommandHostAsync();

        var (exitCode, output, _) = await RunAsync(services, "status");

        exitCode.Should().Be(0, output);
        output.Should().Contain("Nothing waits or runs.");
        output.Should().MatchRegex(@"(?m)^default\s+0\s+0\s+0\s+0\s+-\s+-\s+-$", "the queues of the build's jobs are listed");
    }

    [Fact]
    public async Task Spec0082_FR020_OnAHostWithOneDatabase_TheTenantOptions_AreAUsageError() {
        var (_, services) = await CommandHostAsync();

        var tenant = await RunAsync(services, "status", "--tenant", "acme");
        var json = await RunAsync(services, "status", "--json", "--catalog");
        var unknown = await RunAsync(services, "status", "--everything");

        tenant.ExitCode.Should().Be(2);
        tenant.Output.Should().Contain("jobs status --tenant acme acts on a store per tenant; this host keeps one database.");
        json.ExitCode.Should().Be(2);
        json.Output.Should().BeEmpty("a JSON run writes nothing but the document on the output");
        json.Error.Should().Contain("this host keeps one database");
        unknown.ExitCode.Should().Be(2);
        unknown.Output.Should().Contain("does not take --everything");
    }

    // A node whose registrations the test keeps: the command builds its own provider from them, as on the command line.
    private async Task<(JobTestHost Host, IServiceCollection Services)> CommandHostAsync(
        Action<IServiceCollection>? configure = null) {
        IServiceCollection? registrations = null;
        var host = await HostAsync(configure: services => {
            configure?.Invoke(services);
            registrations = services;
        });
        return (host, registrations!);
    }

    private static async Task PauseQueueAsync(JobTestHost host, string queue, string note) {
        await using var scope = host.CreateScope();
        await scope.Get<Elarion.Jobs.JobQueues>().PauseAsync(queue, note, Ct);
    }

    private static async Task<(long Workers, long Schedules, long Waiting, long Jobs)> SnapshotAsync(JobTestHost host) {
        return (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_job_workers"),
            await host.ValueAsync<long>($"SELECT count(*) FROM elarion_job_schedules"),
            await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state = {"waiting"}"),
            await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs"));
    }

    /// <summary>Runs <c>jobs &lt;args&gt;</c> with the command the registrations hold, as the command line finds it.</summary>
    internal static async Task<(int ExitCode, string Output, string Error)> RunAsync(IServiceCollection services,
        params string[] args) {
        var command = services
            .Where(static descriptor => descriptor.ServiceType == typeof(IElarionCommand))
            .Select(static descriptor => descriptor.ImplementationInstance)
            .OfType<IElarionCommand>()
            .Single(static command => command.Groups.Contains("jobs"));
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await command.RunAsync(new ElarionCommandContext {
            Services = services,
            Configuration = new ConfigurationBuilder().Build(),
            Environment = new CommandEnvironment(),
            Arguments = ["jobs", .. args],
            Output = output,
            Error = error
        }, Ct);
        return (exitCode, output.ToString(), error.ToString());
    }

    // Stores jobs of a queue in a state as a node leaves them, each due when it was enqueued.
    private static async Task StoreAsync(JobTestHost host, string queue, string state, DateTimeOffset due, int count,
        string name = "test.plain") {
        var command = JsonSerializer.Serialize(new PlainJob("stored"), TestJobsJsonContext.Default.PlainJob);
        var attempt = state == "waiting" ? 0 : 1;
        for (var index = 0; index < count; index++) {
            var enqueued = due.AddSeconds(index);
            DateTimeOffset? ended = state is "waiting" or "running" ? null : enqueued;
            await host.ExecuteAsync(
                $"""
                 INSERT INTO elarion_jobs (id, name, job_key, queue, command, state, single_waiting, due_on_utc, attempt,
                     failures, losses, cancel_requested, enqueued_on_utc, ended_on_utc)
                 VALUES ({Guid.CreateVersion7()}, {name}, NULL, {queue}, {command}, {state}, {false}, {enqueued}, {attempt},
                     0, 0, {false}, {enqueued}, {ended})
                 """);
        }
    }

    internal sealed class CommandEnvironment : IHostEnvironment {
        public string EnvironmentName { get; set; } = Environments.Production;

        public string ApplicationName { get; set; } = "Elarion.Tests";

        public string ContentRootPath { get; set; } = Path.GetTempPath();

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

/// <summary><c>jobs status</c> on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobStatusCommandTests(PostgreSqlJobStoreFixture fixture)
    : JobStatusCommandTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary><c>jobs status</c> on SQLite.</summary>
public sealed class SqliteJobStatusCommandTests(SqliteJobStoreFixture fixture)
    : JobStatusCommandTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>
/// <c>jobs status</c> under a store per tenant (spec 0082, FR-020): it covers the tenant catalog and every active
/// tenant's store, each as a section of its own, and <c>--tenant</c> limits it to one. The stores are SQLite files.
/// </summary>
public sealed class JobStatusTenantStoreCommandTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture>, IDisposable {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _catalog = fixture.CreateConnectionString();
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "elarion_tenant_status_" + Guid.CreateVersion7().ToString("N"));

    [Fact]
    public async Task Spec0082_FR020_UnderAStorePerTenant_ItCoversTheCatalogAndEveryTenant_AndTenantLimitsItToOne() {
        var services = Registrations();
        await using (var host = TenantHost.Create(Register)) {
            await host.MigrateAsync(Ct);
            await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
            await host.Stores.ProvisionAsync("globex", cancellationToken: Ct);
            await using var scope = host.Enter("acme");
            await scope.ServiceProvider.GetRequiredService<ISqlSession>().ExecuteAsync(
                $"""
                 INSERT INTO elarion_jobs (id, name, job_key, queue, command, state, single_waiting, due_on_utc, attempt,
                     failures, losses, cancel_requested, enqueued_on_utc, tenant_id)
                 VALUES ({Guid.CreateVersion7()}, {"reports.build"}, NULL, {"default"}, {"{}"}, {"waiting"}, {false},
                     {DateTimeOffset.UtcNow}, 0, 0, 0, {false}, {DateTimeOffset.UtcNow}, {"acme"})
                 """, Ct);
        }

        var all = await JobStatusCommandTests.RunAsync(services, "status");
        var globex = await JobStatusCommandTests.RunAsync(services, "status", "--tenant", "globex");
        var json = await JobStatusCommandTests.RunAsync(services, "status", "--json");
        var catalog = await JobStatusCommandTests.RunAsync(services, "status", "--catalog");

        all.ExitCode.Should().Be(1, all.Output);
        all.Output.Should().Contain("Catalog:").And.Contain("Tenant 'acme':").And.Contain("Tenant 'globex':");
        var acme = all.Output[all.Output.IndexOf("Tenant 'acme':", StringComparison.Ordinal)..all.Output.IndexOf("Tenant 'globex':", StringComparison.Ordinal)];
        acme.Should().MatchRegex(@"(?m)^reports\.build\s+1\s+0");
        globex.ExitCode.Should().Be(0, globex.Output);
        globex.Output.Should().Contain("Tenant 'globex':").And.NotContain("Catalog:").And.NotContain("acme")
            .And.NotContain("reports.build");
        catalog.ExitCode.Should().Be(0, catalog.Output);
        catalog.Output.Should().Contain("Catalog:").And.NotContain("Tenant '");

        json.ExitCode.Should().Be(1);
        using var document = JsonDocument.Parse(json.Output);
        var stores = document.RootElement.GetProperty("stores").EnumerateArray()
            .Select(static store => (store.GetProperty("kind").GetString(), store.GetProperty("tenantId").GetString()))
            .ToList();
        stores.Should().Equal(("Catalog", null), ("Tenant", "acme"), ("Tenant", "globex"));
    }

    private ServiceCollection Registrations() {
        return TenantHost.Register(Register);
    }

    private void Register(IServiceCollection services) {
        services.AddElarionSqliteTenantStores(_catalog, _directory);
        services.AddLogging();
        JobStoreRegistration.Add(services, StoreHost.Sql, new JobScript { Default = static _ => Task.FromResult(Result.Success()) },
            runWorker: false);
    }

    public void Dispose() {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try {
            Directory.Delete(_directory, true);
        }
        catch (IOException) {
            // Best-effort temp cleanup.
        }
    }
}
