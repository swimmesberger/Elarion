using Elarion.Sql.Tenancy;
using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Jobs;
using Elarion.Jobs.Operations;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// A page follows a job (spec 0082, FR-028, FR-029, FR-042 to FR-045): every change of a job's state and every stored
/// progress report reaches the client event <c>jobs.changed</c> once it committed, for the audiences that may read the
/// job, carrying nothing the application wrote; a host without client events, and a publisher that fails or blocks, change
/// nothing for the jobs.
/// </summary>
public abstract class JobChangedTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    // A page follows a job (P2)

    [Fact]
    public async Task Spec0082_FR028_EveryStateChange_IsPublishedOnce_AfterItCommitted() {
        var publisher = new RecordingPublisher();
        var host = await HostAsync(configure: Events(publisher));
        var tag = Tag();
        Script.On(tag, async call => {
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await StateAsync(publisher, job.Id, JobState.Waiting);
        await host.StartWorkerAsync();
        await StateAsync(publisher, job.Id, JobState.Running);
        Script.Release(tag);
        var ended = await StateAsync(publisher, job.Id, JobState.Succeeded);
        await Task.Delay(2 * JobChangeFeed.Window, Ct);

        publisher.Of(job.Id).Select(static p => p.Event.State).Should().Equal(JobState.Waiting, JobState.Running,
            JobState.Succeeded);
        publisher.Of(job.Id).Should().OnlyContain(static p => p.Scope == ClientEventScope.NoTenant);
        ended.Attempts.Should().Be(1);
        ended.EndedAt.Should().NotBeNull();
        ended.Name.Should().Be("test.no-transaction");
        ended.Queue.Should().Be("default");
    }

    [Fact]
    public async Task Spec0082_FR028_AFailedAttempt_IsPublishedAsWaitingAgain() {
        var publisher = new RecordingPublisher();
        var host = await RunningHostAsync(configure: Events(publisher));
        var tag = Tag();
        Script.On(tag, static _ => throw new InvalidOperationException("The first attempt fails."));

        var job = await host.EnqueueAsync(new SlowRetryJob(tag));

        var waiting = await ForAsync(() => publisher.Of(job.Id)
            .Select(static p => p.Event).FirstOrDefault(static e => e is { State: JobState.Waiting, Attempts: 1 }));
        waiting.EndedAt.Should().BeNull();
    }

    [Fact]
    public async Task Spec0082_FR028_AnEnqueueThatRollsBack_PublishesNothing_AndOneThatCommits_OnlyAfterTheCommit() {
        var publisher = new RecordingPublisher();
        var host = await HostAsync(configure: Events(publisher));
        Guid rolledBack, nestedRolledBack, committed;

        await using (var scope = host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            rolledBack = (await scope.Get<IJobs>().EnqueueAsync(new PlainJob(Tag()), Ct)).Id;
            await unit.RollbackAsync(Ct);
        }

        await using (var scope = host.CreateScope()) {
            await using var outer = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            await using (var nested = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct)) {
                nestedRolledBack = (await scope.Get<IJobs>().EnqueueAsync(new PlainJob(Tag()), Ct)).Id;
                await nested.RollbackAsync(Ct);
            }

            await outer.CommitAsync(Ct);
        }

        await using (var scope = host.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            committed = (await scope.Get<IJobs>().EnqueueAsync(new PlainJob(Tag()), Ct)).Id;
            await Task.Delay(2 * JobChangeFeed.Window, Ct);
            publisher.Of(committed).Should().BeEmpty("the transaction has not committed yet");
            await unit.CommitAsync(Ct);
        }

        await StateAsync(publisher, committed, JobState.Waiting);
        await Task.Delay(2 * JobChangeFeed.Window, Ct);
        publisher.Of(rolledBack).Should().BeEmpty();
        publisher.Of(nestedRolledBack).Should().BeEmpty();
        publisher.Of(committed).Should().ContainSingle();
    }

    [Fact]
    public async Task Spec0082_FR028_ACancel_ACancelByKey_AndARetry_ArePublished() {
        var publisher = new RecordingPublisher();
        var host = await HostAsync(configure: Events(publisher));
        var later = new JobOptions { Delay = TimeSpan.FromHours(1) };
        var job = await host.EnqueueAsync(new PlainJob(Tag()), later);
        var key = Tag();
        var keyed = await host.EnqueueAsync(new KeepJob(Tag(), key), later);
        await StateAsync(publisher, job.Id, JobState.Waiting);

        await using (var scope = host.CreateScope()) {
            var jobs = scope.Get<IJobs>();
            (await jobs.CancelAsync(job.Id, Ct)).Should().Be(JobCancelOutcome.Cancelled);
            (await jobs.CancelWaitingAsync<KeepJob>(key, Ct)).Should().Be(CancelWaitingOutcome.Cancelled);
        }

        var cancelled = await StateAsync(publisher, job.Id, JobState.Cancelled);
        cancelled.EndedAt.Should().NotBeNull();
        (await StateAsync(publisher, keyed.Id, JobState.Cancelled)).Name.Should().Be("test.keep");

        await using (var scope = host.CreateScope())
            (await scope.Get<IJobs>().RetryAsync(job.Id, Ct)).Should().Be(JobRetryOutcome.Waiting);

        await Wait.UntilAsync(() => publisher.Of(job.Id).Count(static p => p.Event.State == JobState.Waiting) == 2);
        publisher.Of(job.Id).Last().Event.EndedAt.Should().BeNull();
    }

    [Fact]
    public async Task Spec0082_FR028_AStoredProgressReport_IsPublished() {
        var publisher = new RecordingPublisher();
        var host = await RunningHostAsync(configure: Events(publisher));
        var tag = Tag();
        Script.On(tag, async call => {
            await call.Context.ReportAsync(40, "page 4 of 10", call.Token);
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new NoTransactionJob(tag));

        var reported = await ForAsync(() => publisher.Of(job.Id).Select(static p => p.Event)
            .FirstOrDefault(static e => e.Progress is { Percent: 40 }));
        reported.State.Should().Be(JobState.Running);
        reported.Progress!.Text.Should().Be("page 4 of 10");
        Script.Release(tag);
        var ended = await StateAsync(publisher, job.Id, JobState.Succeeded);
        ended.Progress.Should().BeEquivalentTo(reported.Progress, "the last report stays after the job ended");
    }

    [Fact]
    public async Task Spec0082_FR029_FR043_TheEvent_CarriesNeitherTheKey_NorTheError_NorTheCommand() {
        var publisher = new RecordingPublisher();
        var host = await RunningHostAsync(configure: Events(publisher));
        var tag = Tag();
        var key = "secret-key-" + Tag();
        const string error = "The customer's e-mail address bounced.";
        Script.On(tag, static _ => throw new InvalidOperationException(error));

        var job = await host.EnqueueAsync(new KeyedJob(tag, key));
        await Wait.UntilAsync(() => publisher.Of(job.Id).Any(static p => p.Event is { Attempts: >= 1, State: not JobState.Running }));

        (await host.GetAsync(job.Id)).LastError.Should().NotBeNull("the job's error is stored");
        foreach (var (published, _) in publisher.Of(job.Id)) {
            var text = published.ToString();
            text.Should().NotContain(key).And.NotContain(error).And.NotContain(tag);
        }
    }

    [Fact]
    public async Task Spec0082_FR042_ATenantsJob_IsPublishedForItsTenantAndNoTenant_AJobWithoutOne_ForNoTenantOnly() {
        var publisher = new RecordingPublisher();
        var host = await HostAsync(configure: services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
            Events(publisher)(services);
        });
        var later = new JobOptions { Delay = TimeSpan.FromHours(1) };

        var ofAcme = await EnqueueInAsync(host, "acme", new PlainJob(Tag()), later);
        var ofNone = await host.EnqueueAsync(new PlainJob(Tag()), later);
        await StateAsync(publisher, ofAcme.Id, JobState.Waiting);
        await StateAsync(publisher, ofNone.Id, JobState.Waiting);
        await Task.Delay(2 * JobChangeFeed.Window, Ct);

        publisher.Of(ofAcme.Id).Select(static p => p.Scope).Should()
            .BeEquivalentTo([ClientEventScope.Tenant("acme"), ClientEventScope.NoTenant]);
        publisher.Of(ofNone.Id).Select(static p => p.Scope).Should().Equal(ClientEventScope.NoTenant);
    }

    [Fact]
    public async Task Spec0082_FR045_AHostWithoutClientEvents_RunsItsJobsAsBefore() {
        var host = await RunningHostAsync();
        host.Services.GetRequiredService<JobChangeFeed>().IsActive.Should().BeFalse();

        var job = await host.EnqueueAsync(new PlainJob(Tag()));

        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
    }

    [Fact]
    public async Task Spec0082_FR045_APublisherThatThrows_FailsNoJobAndNoEnqueue() {
        var publisher = new RecordingPublisher { Before = static _ => throw new InvalidOperationException("The broadcaster is down.") };
        var host = await RunningHostAsync(configure: Events(publisher));
        var tag = Tag();
        Script.On(tag, async call => {
            await call.Context.ReportAsync(10, "started", call.Token);
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new NoTransactionJob(tag));

        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        await Wait.UntilAsync(() => publisher.Calls > 0);
        publisher.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0082_FR045_APublisherThatBlocks_NeverHoldsUpAnEnqueue_ARun_OrAClaim() {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publisher = new RecordingPublisher { Before = _ => release.Task };
        try {
            var host = await RunningHostAsync(configure: Events(publisher));

            var jobs = new List<Guid>();
            for (var i = 0; i < 20; i++) jobs.Add((await host.EnqueueAsync(new PlainJob(Tag()))).Id);

            foreach (var id in jobs) await host.WaitForStateAsync(id, JobState.Succeeded);

            // The jobs may all end inside the first window, before its send begins: wait for the send, then see that it
            // is the only one, held in the publisher while every job has already ended.
            await Wait.UntilAsync(() => publisher.Calls > 0);
            publisher.Calls.Should().Be(1, "the one send waits in the publisher, and nothing else waits for it");
        }
        finally {
            release.SetResult();
        }
    }

    // Client events with the module's topic, published to the test's recorder.
    internal static Action<IServiceCollection> Events(RecordingPublisher publisher) {
        return services => {
            JobsClientEventExtensions.AddJobsClientEvents(services);
            services.AddSingleton<IClientEventPublisher>(publisher);
        };
    }

    private static Task<JobChanged> StateAsync(RecordingPublisher publisher, Guid id, JobState state) {
        return ForAsync(() => publisher.Of(id).Select(static p => p.Event).FirstOrDefault(e => e.State == state));
    }

    // The first value read that is there, within the suites' wait.
    private static async Task<T> ForAsync<T>(Func<T?> read) where T : class {
        T? value = null;
        await Wait.UntilAsync(() => (value = read()) is not null);
        return value!;
    }
}

/// <summary>Following jobs on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobChangedTests(PostgreSqlJobStoreFixture fixture)
    : JobChangedTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Following jobs on SQLite.</summary>
public sealed class SqliteJobChangedTests(SqliteJobStoreFixture fixture)
    : JobChangedTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>
/// Following jobs under a store per tenant (spec 0082, FR-042): a tenant's job is told to its tenant only, since a caller in
/// no tenant reads the application's own store there; a job of that store is told to those in no tenant.
/// </summary>
public sealed class JobChangedTenantStoreTests(SqliteMigrationsFixture fixture) : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _catalog = fixture.CreateConnectionString();
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "elarion_tenant_job_changes_" + Guid.CreateVersion7().ToString("N"));

    [Fact]
    public async Task Spec0082_FR042_UnderAStorePerTenant_ATenantsJob_IsPublishedForTheStoresTenantOnly() {
        var publisher = new RecordingPublisher();
        await using var host = TenantHost.Create(services => {
            services.AddElarionTenantStores(SqliteTenantStores.In(_catalog, _directory));
            services.AddLogging();
            JobStoreRegistration.Add(services, StoreHost.Sql, new JobScript());
            JobsClientEventExtensions.AddJobsClientEvents(services);
            services.AddSingleton<IClientEventPublisher>(publisher);
        });
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);

        Guid id;
        await using (var scope = host.Enter("acme"))
            id = (await scope.ServiceProvider.GetRequiredService<IJobs>()
                .EnqueueAsync(new PlainJob("t" + Guid.CreateVersion7().ToString("N")),
                    new JobOptions { Delay = TimeSpan.FromHours(1) }, Ct)).Id;

        await Wait.UntilAsync(() => publisher.Of(id).Count > 0);
        await Task.Delay(2 * JobChangeFeed.Window, Ct);
        publisher.Of(id).Select(static p => p.Scope).Should().Equal(ClientEventScope.Tenant("acme"));
        publisher.Of(id).Single().Event.State.Should().Be(JobState.Waiting);
    }
}
