using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Resilience;
using Elarion.Hosting;
using Elarion.Jobs;
using Elarion.Queues;
using Elarion.Migrations;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Migrations;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>The test support of jobs on SQLite.</summary>
public sealed class SqliteJobTestSupportTests : JobTestSupportScenarios {
    protected override TestDatabaseServer Server => SqliteTestServer.Default;

    protected override void AddDatabase(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionSqlite(database.ConnectionString);
    }

    protected override void UseDatabase(Elarion.Abstractions.Hosting.IElarionBuilder elarion, ElarionTestDatabase database) {
        elarion.UseSqlite(database.ConnectionString);
    }

    protected override void AddTenantStores(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionTenantStores(SqliteTenantStores.In(database.ConnectionString, database.TenantDirectory!));
    }
}

/// <summary>The test support of jobs on PostgreSQL.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobTestSupportTests : JobTestSupportScenarios {
    protected override TestDatabaseServer Server => PostgreSqlTestServer.Default;

    protected override void AddDatabase(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionPostgreSql(database.ConnectionString);
    }

    protected override void UseDatabase(Elarion.Abstractions.Hosting.IElarionBuilder elarion, ElarionTestDatabase database) {
        elarion.UsePostgreSql(database.ConnectionString);
    }

    protected override void AddTenantStores(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionTenantStores(PostgreSqlTenantStores.On(database.ConnectionString));
    }
}

/// <summary>
/// The test support of jobs (spec 0068, FR-049, the scenario "Testing"): a test lists the jobs a command enqueued and
/// runs the due ones on itself, through the worker's own code, by the host's clock, with the host's worker off; a scope
/// that rolls back lists its own; a host without the job store or with its worker on is refused, naming why.
/// </summary>
public abstract class JobTestSupportScenarios {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly JobScript _script = new() { Default = static _ => Task.FromResult(Result.Success()) };
    // PostgreSQL keeps microseconds, and a clock on Linux counts in ticks of 100 ns: a due time read back from the store
    // is compared with this clock, so the clock starts at a time the store keeps whole.
    private readonly FakeTimeProvider _clock = new(WholeMicroseconds(DateTimeOffset.UtcNow));

    protected abstract TestDatabaseServer Server { get; }

    protected abstract void AddDatabase(IServiceCollection services, ElarionTestDatabase database);

    protected abstract void UseDatabase(Elarion.Abstractions.Hosting.IElarionBuilder elarion, ElarionTestDatabase database);

    protected abstract void AddTenantStores(IServiceCollection services, ElarionTestDatabase database);

    [Fact]
    public async Task Spec0068_Testing_ATestThatSendsACommand_AssertsWhichJobsItEnqueued_AndRunsTheDueOnes_WithoutAWorker() {
        await using var host = await StartAsync(new ComposedHost(this));
        var tag = Tag();
        await host.ResetAsync(Ct);

        var placed = await host.RunInScopeAsync((services, ct) => services.GetRequiredService<IHandlerSender>()
            .SendAsync<PlaceOrder, int>(new PlaceOrder(tag), ct).AsTask(), cancellationToken: Ct);

        placed.IsSuccess.Should().BeTrue();
        var mails = await host.Jobs.EnqueuedAsync<PlainJob>(Ct);
        var mail = mails.Should().ContainSingle().Which;
        mail.Command.Should().Be(new PlainJob(tag));
        mail.State.Should().Be(JobState.Waiting);
        mail.DueAt.Should().Be(_clock.GetUtcNow());
        var later = (await host.Jobs.EnqueuedAsync<DeferredJob>(Ct)).Should().ContainSingle().Which;
        later.DueAt.Should().Be(_clock.GetUtcNow() + TimeSpan.FromMinutes(10));

        var runs = await host.Jobs.RunDueAsync(Ct);

        var run = runs.Should().ContainSingle("the delayed job is not due by the host's clock").Which;
        run.Succeeded.Should().BeTrue();
        run.Command.Should().Be(new PlainJob(tag));
        run.Attempt.Should().Be(1);
        run.Job.Id.Should().Be(mail.Id);
        var call = _script.CallsOf(tag).Should().ContainSingle().Which;
        call.IsJob.Should().BeTrue("the handler ran as the job, through its pipeline");
        call.JobId.Should().Be(mail.Id);
        (await host.Jobs.EnqueuedAsync<PlainJob>(Ct)).Single().State.Should().Be(JobState.Succeeded);
        (await host.Jobs.EnqueuedAsync<DeferredJob>(Ct)).Single().State.Should().Be(JobState.Waiting);

        _clock.Advance(TimeSpan.FromMinutes(10));
        var afterTheClock = await host.Jobs.RunDueAsync(Ct);

        afterTheClock.Should().ContainSingle().Which.Command.Should().Be(new DeferredJob(tag));
        (await host.Jobs.RunDueAsync(Ct)).Should().BeEmpty();
        (await WorkerRowsAsync(host)).Should().Be(0, "a drain leaves no worker row for the next test");
    }

    [Fact]
    public async Task Spec0082_FR022_FR023_ATest_ReadsTheProgressAndTheSavedStateOfAJobItRan() {
        await using var host = await StartAsync(new JobsHost(this));
        var tag = Tag();
        _script.On(tag, async call => {
            await call.Context.SaveAsync(new JobCursor(3), call.Token);
            await call.Context.ReportAsync(30, "page 3 of 10", call.Token);
            return Result.Success();
        });
        var job = await EnqueueAsync(host, new NoTransactionJob(tag));

        var run = (await host.Jobs.RunDueAsync(Ct)).Should().ContainSingle().Which;

        run.Job.Progress!.Percent.Should().Be(30);
        run.Job.Progress.Text.Should().Be("page 3 of 10");
        run.Job.Progress.ReportedAt.Should().Be(_clock.GetUtcNow());
        (await host.Jobs.EnqueuedAsync<NoTransactionJob>(Ct)).Single().Info.Progress.Should().Be(run.Job.Progress);
        (await host.Jobs.SavedStateAsync<JobCursor>(job.Id, Ct)).Should().Be(new JobCursor(3));
        (await host.Jobs.SavedStateAsync<JobCursor>(Guid.CreateVersion7(), Ct)).Should().BeNull();
    }

    [Fact]
    public async Task Spec0068_FR049_AFailedAttempt_IsReturnedNotThrown_AndItsRetryTenSecondsAway_IsDueOnlyOnceTheClockMoved() {
        await using var host = await StartAsync(new JobsHost(this));
        var tag = Tag();
        _script.On(tag, static call => Task.FromResult(call.Attempt == 1
            ? Result.Failure(AppError.Internal("Down.", "test.down"))
            : Result.Success()));
        var job = await EnqueueAsync(host, new SlowRetryJob(tag));

        var first = await host.Jobs.RunDueAsync(Ct);

        var failed = first.Should().ContainSingle().Which;
        failed.Succeeded.Should().BeFalse();
        failed.Error!.Code.Should().Be("test.down");
        failed.Job.State.Should().Be(JobState.Waiting, "the job waits for its retry");
        failed.Job.DueAt.Should().Be(_clock.GetUtcNow() + TimeSpan.FromSeconds(10));
        (await host.Jobs.RunDueAsync(Ct)).Should().BeEmpty();
        _clock.Advance(TimeSpan.FromSeconds(9));
        (await host.Jobs.RunDueAsync(Ct)).Should().BeEmpty("the retry is a second away");

        _clock.Advance(TimeSpan.FromSeconds(1));
        var second = await host.Jobs.RunDueAsync(Ct);

        second.Should().ContainSingle().Which.Should().Match<TestJobRun>(run => run.Succeeded && run.Attempt == 2
            && run.Job.Id == job.Id);
    }

    [Fact]
    public async Task Spec0092_FR030_APostponedAttempt_IsReportedAsPostponed_AndIsDueOnceTheClockMoved() {
        await using var host = await StartAsync(new JobsHost(this));
        var tag = Tag();
        var busy = true;
        _script.On(tag, call => Task.FromResult(busy
            ? Result.Failure(AppError.RetryAfter(TimeSpan.FromMinutes(5), "Busy."))
            : Result.Success()));
        await EnqueueAsync(host, new PlainJob(tag));

        var postponed = (await host.Jobs.RunDueAsync(Ct)).Should().ContainSingle().Which;
        (await host.Jobs.RunDueAsync(Ct)).Should().BeEmpty();
        _clock.Advance(TimeSpan.FromMinutes(5));
        busy = false;
        var second = (await host.Jobs.RunDueAsync(Ct)).Should().ContainSingle().Which;

        postponed.Postponed.Should().BeTrue();
        postponed.Succeeded.Should().BeFalse();
        postponed.Job.State.Should().Be(JobState.Waiting);
        second.Postponed.Should().BeFalse();
        second.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0068_FR049_AJobThatKeepsEnqueueingItself_StopsTheRun_WithAnExceptionThatNamesIt() {
        await using var host = await StartAsync(new JobsHost(this));
        var tag = Tag();
        _script.On(tag, async call => {
            await call.Services.GetRequiredService<IJobs>().EnqueueAsync(new PlainJob(tag), call.Token);
            return Result.Success();
        });
        await EnqueueAsync(host, new PlainJob(tag));

        var run = async () => await host.Jobs.RunDueAsync(maxRuns: 20, Ct);

        (await run.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain("After 20 calls").And.Contain("'job:test.plain'").And.Contain("is still due");
        _script.CallsOf(tag).Should().HaveCount(20);
        (await WorkerRowsAsync(host)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0068_FR049_CancellingTheRun_CancelsTheRunningHandler_AndTheJobWaitsAgain() {
        await using var host = await StartAsync(new JobsHost(this));
        var tag = Tag();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _script.On(tag, async call => {
            await cancel.CancelAsync();
            await Task.Delay(Timeout.Infinite, call.Token);
            return Result.Success();
        });
        var job = await EnqueueAsync(host, new NoTransactionJob(tag));

        // The limit only ends a test whose handler never stops.
        var run = async () => await host.Jobs.RunDueAsync(cancel.Token).WaitAsync(TimeSpan.FromSeconds(15), Ct);

        await run.Should().ThrowAsync<OperationCanceledException>();
        var waiting = (await host.Jobs.EnqueuedAsync<NoTransactionJob>(Ct)).Should().ContainSingle(j => j.Id == job.Id).Which;
        waiting.State.Should().Be(JobState.Waiting, "a run that was cut off uses up no attempt");
        waiting.Info.LastError.Should().BeNull();
        (await WorkerRowsAsync(host)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0068_FR049_TheDueJobs_RunOneAtATime_InTheOrderOfTheirDueTimes_AcrossQueues() {
        await using var host = await StartAsync(new JobsHost(this));
        var tag = Tag();
        var order = new List<string>();
        _script.Default = call => {
            lock (order) order.Add(call.Command.GetType().Name);
            return Task.FromResult(Result.Success());
        };
        await EnqueueAsync(host, new PlainJob(tag), TimeSpan.FromMinutes(3));
        await EnqueueAsync(host, new ReportJob(tag), TimeSpan.FromMinutes(1));
        await EnqueueAsync(host, new NoTransactionJob(tag), TimeSpan.FromMinutes(2));
        await EnqueueAsync(host, new DeferredJob(tag), TimeSpan.FromHours(1));
        _clock.Advance(TimeSpan.FromMinutes(5));

        var runs = await host.Jobs.RunDueAsync(Ct);

        runs.Select(static run => run.Job.Name).Should().Equal("test.report", "test.no-transaction", "test.plain");
        order.Should().Equal(nameof(ReportJob), nameof(NoTransactionJob), nameof(PlainJob));
        (await host.Jobs.EnqueuedAsync<DeferredJob>(Ct)).Single().State.Should().Be(JobState.Waiting);
    }

    [Fact]
    public async Task Spec0084_FR049_TheDueJobs_RunInTheOrderTheClaimTakesThem_TheQueueOfTheHighestPriorityFirst() {
        await using var host = await StartAsync(new JobsHost(this, configure: static services =>
            services.Configure<QueuesOptions>(static options =>
                options.ByName["reports"] = new QueueOptions { Priority = 10 })));
        var tag = Tag();
        var order = new List<string>();
        _script.Default = call => {
            lock (order) order.Add(call.Command.GetType().Name);
            return Task.FromResult(Result.Success());
        };
        await EnqueueAsync(host, new PlainJob(tag), TimeSpan.FromMinutes(1));
        await EnqueueAsync(host, new NoTransactionJob(tag), TimeSpan.FromMinutes(2));
        await EnqueueAsync(host, new ReportJob(tag), TimeSpan.FromMinutes(3));
        await EnqueueAsync(host, new ReportJob(tag), TimeSpan.FromMinutes(4));
        _clock.Advance(TimeSpan.FromMinutes(5));

        var runs = await host.Jobs.RunDueAsync(Ct);

        runs.Select(static run => run.Job.Name).Should()
            .Equal(["test.report", "test.report", "test.plain", "test.no-transaction"],
                "the queue 'reports' has the higher priority, so its jobs go first, each queue's in the order of its due times");
        order.Should().Equal(nameof(ReportJob), nameof(ReportJob), nameof(PlainJob), nameof(NoTransactionJob));
    }

    [Fact]
    public async Task Spec0093_FR019_AWeight_ChangesNothingInTheOrderOfTheDrain() {
        await using var host = await StartAsync(new JobsHost(this, configure: static services =>
            services.Configure<QueuesOptions>(static options =>
                options.ByName["reports"] = new QueueOptions { Weight = 1000 })));
        var tag = Tag();
        _script.Default = static _ => Task.FromResult(Result.Success());
        await EnqueueAsync(host, new PlainJob(tag), TimeSpan.FromMinutes(1));
        await EnqueueAsync(host, new ReportJob(tag), TimeSpan.FromMinutes(2));
        await EnqueueAsync(host, new NoTransactionJob(tag), TimeSpan.FromMinutes(3));
        await EnqueueAsync(host, new ReportJob(tag), TimeSpan.FromMinutes(4));
        _clock.Advance(TimeSpan.FromMinutes(5));

        var runs = await host.Jobs.RunDueAsync(Ct);

        runs.Select(static run => run.Job.Name).Should()
            .Equal("test.plain", "test.report", "test.no-transaction", "test.report");
    }

    [Fact]
    public async Task Spec0068_FR049_ATestScope_ListsWhatItsTransactionEnqueued_WhichTheFixtureDoesNotSee() {
        await using var host = await StartAsync(new JobsHost(this));
        var tag = Tag();

        await using (var scope = await host.BeginScopeAsync(cancellationToken: Ct)) {
            await scope.GetRequiredService<IJobs>().EnqueueAsync(new PlainJob(tag), Ct);

            (await scope.Jobs.EnqueuedAsync<PlainJob>(Ct)).Should().ContainSingle().Which.Command.Tag.Should().Be(tag);
            (await host.Jobs.EnqueuedAsync<PlainJob>(Ct)).Should().BeEmpty("the scope has not committed");
        }

        (await host.Jobs.EnqueuedAsync<PlainJob>(Ct)).Should().BeEmpty("the scope rolled back");
    }

    [Fact]
    public async Task Spec0068_FR049_RunningTheDueJobs_Commits_SoTheNextTestScopeStartsFromAReset() {
        await using var host = await StartAsync(new JobsHost(this));
        // A scope first, so the fixture holds nothing as committed; the job then commits behind its back.
        await (await host.BeginScopeAsync(cancellationToken: Ct)).DisposeAsync();
        await using (var behind = host.Services.CreateAsyncScope())
            await behind.ServiceProvider.GetRequiredService<IJobs>().EnqueueAsync(new PlainJob(Tag()), Ct);

        (await host.Jobs.RunDueAsync(Ct)).Should().ContainSingle();

        await using var scope = await host.BeginScopeAsync(cancellationToken: Ct);
        (await scope.Jobs.EnqueuedAsync<PlainJob>(Ct)).Should().BeEmpty("the drain's writes were reset");
    }

    [Fact]
    public async Task Spec0068_FR049_AHostThatRunsItsOwnWorker_IsRefused_NamingTheSetting() {
        await using var host = await StartAsync(new JobsHost(this, runWorker: true));
        await EnqueueAsync(host, new PlainJob(Tag()));

        var run = async () => await host.Jobs.RunDueAsync(Ct);

        (await run.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain("Elarion:Queues:RunWorker").And.Contain("race");
        (await host.Jobs.EnqueuedAsync<PlainJob>(Ct)).Should().ContainSingle()
            .Which.State.Should().Be(JobState.Waiting, "the list still works, and nothing ran");
    }

    [Fact]
    public async Task Spec0068_FR049_AHostWithoutTheJobStore_IsRefused_SayingWhatToReference() {
        await using var host = await StartAsync(new NoJobsHost(this));

        var list = async () => await host.Jobs.EnqueuedAsync<PlainJob>(Ct);
        var run = async () => await host.Jobs.RunDueAsync(Ct);

        (await list.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Elarion.Jobs");
        (await run.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Elarion.Jobs");
        await using var scope = await host.BeginScopeAsync(cancellationToken: Ct);
        var inScope = async () => await scope.Jobs.EnqueuedAsync<PlainJob>(Ct);
        (await inScope.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Elarion.Jobs");
    }

    [Fact]
    public void Spec0068_FR049_TheTestSupport_DoesNotReferenceTheJobStore() {
        typeof(ElarionTestFixture).Assembly.GetReferencedAssemblies().Select(static name => name.Name)
            .Should().NotContain("Elarion.Jobs", "a host the test composes would get the store's tables and worker unasked");
    }

    [Fact]
    public async Task Spec0068_FR049_UnderAStorePerTenant_TheJobsOfOneTenant_AreListedAndRunInsideIt() {
        await using var host = await StartAsync(new TenantJobsHost(this));
        var tag = Tag();
        await host.RunInScopeAsync("acme", async (services, ct) =>
            await services.GetRequiredService<IJobs>().EnqueueAsync(new PlainJob(tag), ct), cancellationToken: Ct);

        (await host.JobsIn("acme").EnqueuedAsync<PlainJob>(Ct)).Should().ContainSingle();
        (await host.JobsIn("globex").EnqueuedAsync<PlainJob>(Ct)).Should().BeEmpty();
        (await host.JobsIn("globex").RunDueAsync(Ct)).Should().BeEmpty();

        var runs = await host.JobsIn("acme").RunDueAsync(Ct);

        runs.Should().ContainSingle().Which.Succeeded.Should().BeTrue();
        _script.CallsOf(tag).Should().ContainSingle().Which.TenantId.Should().Be("acme");
        (await host.JobsIn("acme").EnqueuedAsync<PlainJob>(Ct)).Single().State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    public async Task Spec0069_FR031_AScheduleDoesNotStartByItself_AndRunningTheDueJobsLeavesItAlone() {
        await using var host = await StartAsync(new JobsHost(this));
        await EnqueueAsync(host, new PlainJob(Tag()));

        var runs = await host.Jobs.RunDueAsync(Ct);

        runs.Should().ContainSingle().Which.Job.Name.Should().Be("test.plain", "a test of one command runs no nightly work");
        (await host.Jobs.EnqueuedAsync<ScheduledJob>(Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0069_FR031_MovingTheClock_StartsTheSchedulesThatBecameDue_AndRunsTheirJobs() {
        await using var host = await StartAsync(new JobsHost(this));

        var first = await host.Jobs.AdvanceAsync(TimeSpan.Zero, Ct);
        first.Should().ContainSingle("an interval starts at once").Which.Command.Should().Be(new ScheduledJob());
        (await host.Jobs.AdvanceAsync(TimeSpan.FromMinutes(59), Ct)).Should().BeEmpty();

        var next = await host.Jobs.AdvanceAsync(TimeSpan.FromMinutes(1), Ct);

        var run = next.Should().ContainSingle().Which;
        run.Succeeded.Should().BeTrue();
        run.Job.PlannedFor.Should().Be(_clock.GetUtcNow());
        _script.Calls.Where(static call => call.Command is ScheduledJob).Should().HaveCount(2);
        (await host.Jobs.RunDueAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0069_FR005_FR031_AComposedHostReadsTheSchedulesPlaceholderFromItsConfiguration() {
        await using var host = await StartAsync(new ComposedHost(this));

        (await host.Jobs.AdvanceAsync(TimeSpan.Zero, Ct)).Should().ContainSingle();
        (await host.Jobs.AdvanceAsync(TimeSpan.FromMinutes(30), Ct))
            .Should().ContainSingle("the configuration sets the interval to thirty minutes");
    }

    [Fact]
    public async Task Spec0069_FR031_UnderAStorePerTenant_MovingTheClockStartsTheScheduleInTheTenantsStore() {
        await using var host = await StartAsync(new TenantJobsHost(this));

        var acme = await host.JobsIn("acme").AdvanceAsync(TimeSpan.Zero, Ct);

        acme.Should().ContainSingle();
        _script.Calls.Where(static call => call.Command is ScheduledJob).Should().ContainSingle()
            .Which.TenantId.Should().Be("acme");
        (await host.JobsIn("globex").EnqueuedAsync<ScheduledJob>(Ct)).Should().BeEmpty();
        (await host.JobsIn("globex").AdvanceAsync(TimeSpan.Zero, Ct)).Should().ContainSingle();
    }

    private async Task<EnqueuedJob> EnqueueAsync<TCommand>(ElarionTestFixture host, TCommand command, TimeSpan? delay = null)
        where TCommand : class, ITestJob {
        return await host.RunInScopeAsync(async (services, ct) => await services.GetRequiredService<IJobs>()
            .EnqueueAsync(command, new JobOptions { Delay = delay }, ct), cancellationToken: Ct);
    }

    private static Task<long> WorkerRowsAsync(ElarionTestFixture host) {
        return host.RunInScopeAsync(async (services, ct) => await services.GetRequiredService<ISqlSession>()
            .QueryValueAsync<long>($"SELECT count(*) FROM elarion_queue_workers", ct), cancellationToken: Ct);
    }

    private static async Task<T> StartAsync<T>(T host) where T : ElarionTestFixture {
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        return host;
    }

    private static DateTimeOffset WholeMicroseconds(DateTimeOffset time) {
        return new DateTimeOffset(time.Ticks - time.Ticks % TimeSpan.TicksPerMicrosecond, time.Offset);
    }

    private static string Tag() {
        return "t" + Guid.NewGuid().ToString("N");
    }

    private void AddJobs(IServiceCollection services, bool runWorker) {
        JobStoreRegistration.Add(services, StoreHost.Sql, _script, runWorker);
        services.AddSingleton<TimeProvider>(_clock);
        AddSchedule(services, "1h");
    }

    // A schedule in every host: the tests of single commands show that it does not run unasked.
    private static void AddSchedule(IServiceCollection services, string every) {
        ScheduleStoreTests.AddScheduled<ScheduledJob>(services, "test.scheduled",
            new JobSchedule { Every = every, CreateCommand = static () => new ScheduledJob() });
    }

    /// <summary>A command that enqueues a mail job now and another job in ten minutes, in its transaction.</summary>
    public sealed record PlaceOrder(string Tag);

    private sealed class PlaceOrderHandler(IJobs jobs) : IHandler<PlaceOrder, Result<int>> {
        public async ValueTask<Result<int>> HandleAsync(PlaceOrder request, CancellationToken ct) {
            await jobs.EnqueueAsync(new PlainJob(request.Tag), ct);
            await jobs.EnqueueAsync(new DeferredJob(request.Tag), new JobOptions { Delay = TimeSpan.FromMinutes(10) }, ct);
            return Result<int>.Success(2);
        }
    }

    /// <summary>A host built by hand on the test database, with the store, the test jobs and the test's clock.</summary>
    private sealed class JobsHost(JobTestSupportScenarios scenarios, bool runWorker = false,
        Action<IServiceCollection>? configure = null)
        : ElarionTestFixture(scenarios.Server) {
        private ServiceProvider? _provider;

        protected override string DatabasePool => $"{GetType().FullName}-{runWorker}";

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            var services = new ServiceCollection();
            services.AddLogging();
            scenarios.AddDatabase(services, database);
            services.AddElarionMigrations(options => options.ApplyOnStartup = false);
            scenarios.AddJobs(services, runWorker);
            configure?.Invoke(services);
            _provider = services.BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }

    /// <summary>A host without the job store.</summary>
    private sealed class NoJobsHost(JobTestSupportScenarios scenarios) : ElarionTestFixture(scenarios.Server) {
        private ServiceProvider? _provider;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            var services = new ServiceCollection();
            services.AddLogging();
            scenarios.AddDatabase(services, database);
            services.AddElarionMigrations(options => {
                options.ApplyOnStartup = false;
                options.AddCodeMigrations(new DelegateCodeMigration("1", "a table of the application",
                    (context, ct) => context.ExecuteSqlAsync("CREATE TABLE notes (note TEXT)", ct)));
            });
            _provider = services.BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }

    /// <summary>
    /// A host composed by the composition entry, as an application's: the package's defaults register the store from
    /// the host's configuration, which switches the worker off.
    /// </summary>
    private sealed class ComposedHost(JobTestSupportScenarios scenarios) : ElarionTestFixture(scenarios.Server) {
        private IHost? _host;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
                EnvironmentName = Environments.Production
            });
            builder.Configuration["Elarion:Queues:RunWorker"] = "false";
            builder.Configuration["Jobs:Scheduled:Every"] = "30m";
            builder.Services.AddLogging();
            builder.Services.AddElarionMigrations(options => options.ApplyOnStartup = false);
            ElarionComposition.Compose(builder, elarion => scenarios.UseDatabase(elarion, database), elarion => {
                elarion.DeclareUse(ElarionCapability.Jobs);
                JobsPackageDefaults.Register(elarion);
                var services = elarion.Services;
                services.AddSingleton(scenarios._script);
                services.AddSingleton(new JobHostKind(StoreHost.Sql));
                services.AddSingleton<TimeProvider>(scenarios._clock);
                services.AddSingleton(new ResiliencePolicyMetadataRegistration {
                    Metadata = new ResiliencePolicyMetadata { Name = JobStoreRegistration.QuickRetry }
                });
                services.AddSingleton(new ResiliencePolicyMetadataRegistration {
                    Metadata = new ResiliencePolicyMetadata { Name = JobStoreRegistration.ShortTimeout }
                });
                services.AddSingleton(new ResiliencePolicyMetadataRegistration {
                    Metadata = new ResiliencePolicyMetadata { Name = JobStoreRegistration.SlowRetry }
                });
                TestJobs.AddAll(services);
                AddSchedule(services, "${Jobs:Scheduled:Every:-1h}");
                services.AddScoped<IHandler<PlaceOrder, Result<int>>>(sp => new TransactionDecorator<PlaceOrder, Result<int>>(
                    new PlaceOrderHandler(sp.GetRequiredService<IJobs>()),
                    sp.GetRequiredService<IUnitOfWork>(),
                    sp.GetServices<IUnitOfWorkFailureTranslator>(),
                    sp.GetServices<IConcurrencyFailureClassifier>(),
                    loggerFactory: sp.GetService<ILoggerFactory>()));
            }, static (services, validate) =>
                services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
            _host = builder.Build();
            return ValueTask.FromResult(_host.Services);
        }

        protected override ValueTask StopHostAsync() {
            _host?.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A store per tenant over the leased catalog, with the store and the test jobs in each tenant's store.</summary>
    private sealed class TenantJobsHost(JobTestSupportScenarios scenarios)
        : TenantStoreTestFixture(scenarios.Server, "acme", "globex") {
        private ServiceProvider? _provider;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            var services = TenantHost.Register(s => {
                s.AddLogging();
                scenarios.AddTenantStores(s, database);
                scenarios.AddJobs(s, runWorker: false);
            });
            _provider = services.BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }
}
