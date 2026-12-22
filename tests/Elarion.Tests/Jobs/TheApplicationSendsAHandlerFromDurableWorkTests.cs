using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Tests.Authorization;
using Elarion.Tests.Operations;
using Elarion.Tests.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>The application's sends from durable work on SQLite.</summary>
public sealed class SqliteTheApplicationSendsAHandlerFromDurableWorkTests(SqliteJobStoreFixture fixture)
    : TheApplicationSendsAHandlerFromDurableWorkTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>The application's sends from durable work on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlTheApplicationSendsAHandlerFromDurableWorkTests(PostgreSqlJobStoreFixture fixture)
    : TheApplicationSendsAHandlerFromDurableWorkTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>
/// Spec 0088, scenario "The application sends a handler and it runs" (FR-007, FR-008, FR-015, FR-016), given 1 and 3,
/// for the contexts that run on the job store: a job's run, a schedule's run and a workflow's steps. Each sends what
/// <see cref="ApplicationSends"/> sends, calling nothing first: the handler that is no operation runs, who may call the
/// operations is not asked, and their resource rule is, against the run's scope, which has no user. The runs advance on
/// the worker's drain, on a fresh database per test.
/// </summary>
public abstract class TheApplicationSendsAHandlerFromDurableWorkTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private readonly HandlerRuns _runs = new();

    [Fact]
    public async Task Spec0088_TheApplicationSendsAHandlerAndItRuns_FromAJob() {
        var host = await HostAsync(configure: AddModule);
        var tag = Tag();
        string? sent = null;
        Script.On(tag, async call => {
            sent = await ApplicationSends.SendAsync(call.Services, call.Token);
            return Result.Success();
        });

        var job = await host.EnqueueAsync(new PlainJob(tag));
        await DrainAsync(host);

        (await host.GetAsync(job.Id)).State.Should().Be(JobState.Succeeded);
        sent.Should().Be(ApplicationSends.WithoutAUser);
        _runs.Ran.Should().Equal(ApplicationSends.RanWithoutAUser);
    }

    [Fact]
    public async Task Spec0088_TheApplicationSendsAHandlerAndItRuns_FromASchedule() {
        var host = await HostAsync(configure: services => {
            AddModule(services);
            ScheduleStoreTests.AddScheduled<ScheduledJob>(services, "test.sends",
                new JobSchedule { Every = "1h", CreateCommand = static () => new ScheduledJob() });
        });
        string? sent = null;
        Script.On(ScheduledJob.Scheduled, async call => {
            sent = await ApplicationSends.SendAsync(call.Services, call.Token);
            return Result.Success();
        });

        await host.Worker.StartDueSchedulesAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), Ct);
        await DrainAsync(host);

        Script.CallsOf(ScheduledJob.Scheduled).Should().ContainSingle().Which.PlannedFor.Should().NotBeNull(
            "the run is the schedule's");
        sent.Should().Be(ApplicationSends.WithoutAUser);
        _runs.Ran.Should().Equal(ApplicationSends.RanWithoutAUser);
    }

    // A workflow sends each handler as a step; the run's method runs again on the test host's replay, which answers the
    // steps from their records, so the handlers ran once.
    [Fact]
    public async Task Spec0088_TheApplicationSendsAHandlerAndItRuns_FromAWorkflow() {
        var host = await HostAsync(configure: services => {
            AddModule(services);
            WorkflowTestRegistration.Add(services, new StepScript());
        });
        var tag = Tag();
        var sent = new ConcurrentQueue<string>();
        WorkflowScripts.On(tag, async (_, run) => {
            var written = await run.StepAsync<WritePage.Command, string>("write", new WritePage.Command("1"));
            var stamped = await run.StepAsync<Stamp.Command, string>("stamp", new Stamp.Command());
            var own = await run.StepAsync<ReadOwnNote.Query, string>("own", new ReadOwnNote.Query("n1"));
            var other = await run.StepAsync<ReadOwnNote.Query, string>("other", new ReadOwnNote.Query("n2"));
            sent.Enqueue(string.Join(", ", Answer(written), Answer(stamped), Answer(own), Answer(other)));
            return Result.Success();
        });

        WorkflowStart start;
        await using (var scope = host.CreateScope())
            start = await scope.Get<IWorkflows>().StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), tag, Ct);
        await host.Services.GetRequiredService<IJobTestSupport>()
            .RunDueAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), 100, Ct);

        await using (var scope = host.CreateScope())
            (await scope.Get<IWorkflows>().GetAsync(start.RunId, Ct))!.State.Should().Be(WorkflowRunState.Succeeded);
        sent.Should().NotBeEmpty().And.AllBe(ApplicationSends.WithoutAUser);
        _runs.Ran.Should().Equal(ApplicationSends.RanWithoutAUser);
    }

    private void AddModule(IServiceCollection services) {
        ApplicationSends.AddModule(services, _runs, new ApplicationSends.NotesOfEd());
    }

    private static Task DrainAsync(JobTestHost host) {
        return host.Worker.DrainAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), 100, Ct);
    }

    private static string Answer(Result<string> result) {
        return result.IsSuccess ? result.Value : result.Error.Kind.ToString();
    }
}
