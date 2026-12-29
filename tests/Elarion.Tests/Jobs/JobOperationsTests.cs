using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Elarion.Jobs;
using Elarion.Jobs.Operations;
using Elarion.JsonRpc.Mcp;
using Elarion.Sql;
using Elarion.Tests.Authorization;
using Elarion.Tests.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using JobSets = Elarion.Jobs.ElarionPermissionSets.Jobs;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The operations of the module Jobs (spec 0082, FR-001 to FR-012 and FR-016), on the real stores: each test composes the
/// module as the generated registration does, with the host's grants, a caller of a role and a recording audit trail,
/// and calls the operations through their pipelines, so the permission and the audit record are those of a host.
/// </summary>
public abstract class JobOperationsTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    internal const string Operator = "operator";
    internal const string Viewer = "viewer";

    /// <summary>Operates the jobs of every tenant, from none.</summary>
    internal const string Application = "application";
    private const string Plain = "test.plain";
    private const string Replace = "test.replace";

    // PostgreSQL keeps microseconds: the times of the stored jobs are whole seconds.
    private static readonly DateTimeOffset Outage = new(2026, 6, 1, 14, 0, 0, TimeSpan.Zero);

    private readonly RecordingAuditTrail _trail = new();

    // An operator runs the failed jobs of an outage again (P1)

    [Fact]
    public async Task Spec0082_FR007_TheFailedJobsOfAnHour_AreListedNewestFirst_APageAtATime_WithoutDuplicates() {
        var host = await OperatorHostAsync();
        var outage = await StoreAsync(host, 40, Plain, "failed", Outage, ended: Outage.AddMinutes(1));
        await StoreAsync(host, 5, Plain, "failed", Outage.AddDays(-1), ended: Outage.AddDays(-1).AddMinutes(1));
        await StoreAsync(host, 3, Plain, "succeeded", Outage, ended: Outage.AddMinutes(1));
        await StoreAsync(host, 3, "test.keyed", "failed", Outage, ended: Outage.AddMinutes(1));
        var filter = OutageFilter();

        var first = await OkAsync(await CallAsync<ListJobs, JobPage>(host, new ListJobs { Filter = filter, Size = 25 }));
        var second = await OkAsync(await CallAsync<ListJobs, JobPage>(host,
            new ListJobs { Filter = filter, Size = 25, After = first.EndCursor }));

        first.Items.Should().HaveCount(25);
        first.HasNext.Should().BeTrue();
        second.Items.Should().HaveCount(15);
        second.HasNext.Should().BeFalse();
        second.HasPrevious.Should().BeTrue();
        var listed = first.Items.Concat(second.Items).ToList();
        listed.Select(static job => job.Id).Should().OnlyHaveUniqueItems()
            .And.Equal(outage.AsEnumerable().Reverse(), "newest first, the order of the enqueue");
        listed.Should().OnlyContain(static job => job.Name == Plain && job.State == JobState.Failed
                                                  && job.Queue == "default" && job.Attempts == 1
                                                  && job.EndedAt != null && job.LastError!.Message == "mail server down");
    }

    [Fact]
    public async Task Spec0082_FR007_OnTheWire_AStateIsReadAndWrittenByItsName_AndTheToolSchemaListsTheNames() {
        var host = await OperatorHostAsync();
        var failed = await StoreAsync(host, 2, Plain, "failed", Outage, ended: Outage.AddMinutes(1));
        await StoreAsync(host, 2, Plain, "succeeded", Outage, ended: Outage.AddMinutes(1));
        // The canonical options of the host, which every transport reads and writes with.
        var json = host.Services.GetRequiredService<IElarionJsonSerialization>();

        var request = JsonSerializer.Deserialize("""{"filter":{"state":"Failed"}}""", json.GetTypeInfo<ListJobs>())!;
        var page = await OkAsync(await CallAsync<ListJobs, JobPage>(host, request));
        var listed = JsonNode.Parse(JsonSerializer.Serialize(page, json.GetTypeInfo<JobPage>()))!;
        var retried = await OkAsync(await CallAsync<RetryJob, RetriedJob>(host, new RetryJob { Id = failed[0] }));
        var answer = JsonNode.Parse(JsonSerializer.Serialize(retried, json.GetTypeInfo<RetriedJob>()))!;
        var schema = JsonNode.Parse(RpcMcpInputSchema.Build(json.GetTypeInfo(typeof(ListJobs)), []).GetRawText())!;

        page.Items.Select(static job => job.Id).Should().BeEquivalentTo(failed);
        listed["items"]!.AsArray().Select(static item => (string?)item!["state"]).Should().Equal("Failed", "Failed");
        ((string?)listed["items"]![0]!["lastError"]!["kind"]).Should().Be("Internal");
        ((string?)answer["outcome"]).Should().Be("Waiting");
        schema["properties"]!["filter"]!["properties"]!["state"]!["enum"]!.AsArray().Select(static name => (string?)name)
            .Should().Equal("Waiting", "Running", "Succeeded", "Failed", "Interrupted", "Cancelled", "Superseded", null);
    }

    [Fact]
    public async Task Spec0082_FR007_TheListFilters_ByQueueKeyAndEnqueueTime_AndAnUnknownCursorIsAValidationError() {
        var host = await OperatorHostAsync();
        var keyed = await StoreAsync(host, 3, Plain, "waiting", Outage, ended: null, key: "item:7", queue: "mail");
        await StoreAsync(host, 2, Plain, "waiting", Outage, ended: null, key: "item:8", queue: "mail");
        await StoreAsync(host, 2, Plain, "waiting", Outage.AddHours(2), ended: null, key: "item:7", queue: "mail");
        await StoreAsync(host, 2, Plain, "waiting", Outage, ended: null, key: "item:7");

        var page = await OkAsync(await CallAsync<ListJobs, JobPage>(host, new ListJobs {
            Filter = new JobFilter { Queue = "mail", Key = "item:7", EnqueuedFrom = Outage, EnqueuedBefore = Outage.AddHours(1) }
        }));
        var malformed = await CallAsync<ListJobs, JobPage>(host, new ListJobs { After = "not-a-cursor" });

        page.Items.Select(static job => job.Id).Should().BeEquivalentTo(keyed);
        page.Items.Should().OnlyContain(static job => job.Key == "item:7" && job.Queue == "mail");
        malformed.IsSuccess.Should().BeFalse();
        malformed.Error.Code.Should().Be(JobsErrors.MalformedCursor);
        malformed.Error.Kind.Should().Be(ErrorKind.Validation);
    }

    [Fact]
    public async Task Spec0165_FR016_AJobKeepsTheTraceItWasEnqueuedIn_AndTheListFindsItInANamedTime() {
        var host = await OperatorHostAsync();
        using var request = new Activity("request").SetIdFormat(ActivityIdFormat.W3C).Start();
        var traced = await host.EnqueueAsync(new PlainJob(Tag()));
        request.Stop();
        Activity.Current = null;
        var untraced = await host.EnqueueAsync(new PlainJob(Tag()));
        var trace = request.TraceId.ToHexString();
        var now = DateTimeOffset.UtcNow;
        var filter = new JobFilter { TraceId = trace, EnqueuedFrom = now.AddDays(-7), EnqueuedBefore = now.AddMinutes(1) };

        var page = await OkAsync(await CallAsync<ListJobs, JobPage>(host, new ListJobs { Filter = filter }));
        var earlier = await OkAsync(await CallAsync<ListJobs, JobPage>(host,
            new ListJobs { Filter = filter with { EnqueuedBefore = now.AddDays(-1) } }));

        page.Items.Should().ContainSingle().Which.Id.Should().Be(traced.Id);
        page.Items[0].TraceId.Should().Be(trace);
        earlier.Items.Should().BeEmpty();
        (await host.GetAsync(untraced.Id)).TraceId.Should().BeNull();
    }

    [Theory]
    [InlineData("nothing", 1, "32 hexadecimal digits")]
    [InlineData("4bf92f3577b34da6a3ce929d0e0e4736", null, "enqueuedFrom")]
    [InlineData("4bf92f3577b34da6a3ce929d0e0e4736", 32, "31 days")]
    [InlineData("4bf92f3577b34da6a3ce929d0e0e4736", -1, "enqueuedFrom")]
    public async Task Spec0165_FR016_AFilterByTrace_WithoutATraceIdOrATime_IsRefused_ByTheListAndByTheChanges(string trace,
        int? days, string why) {
        var host = await OperatorHostAsync();
        var before = Outage;
        var filter = new JobFilter {
            TraceId = trace, EnqueuedFrom = days is { } length ? before.AddDays(-length) : null, EnqueuedBefore = days is null ? null : before
        };

        var list = await CallAsync<ListJobs, JobPage>(host, new ListJobs { Filter = filter });
        var retry = await CallAsync<RetryJobs, RetriedJobs>(host, new RetryJobs { Filter = filter });
        var cancel = await CallAsync<CancelJobs, CancelledJobs>(host, new CancelJobs { Filter = filter });

        foreach (var error in (AppError[])[list.Error, retry.Error, cancel.Error]) {
            error.Code.Should().Be(JobsErrors.InvalidRequest);
            error.Kind.Should().Be(ErrorKind.Validation);
            error.Message.Should().Contain(why);
        }
    }

    [Fact]
    public async Task Spec0082_FR010_RetryMany_RetriesTheFortyOfTheHour_NotTheFiveOfYesterday_AndCountsTheOutcomes() {
        var host = await OperatorHostAsync();
        var outage = await StoreAsync(host, 40, Plain, "failed", Outage, ended: Outage.AddMinutes(1));
        var yesterday = await StoreAsync(host, 5, Plain, "failed", Outage.AddDays(-1), ended: Outage.AddDays(-1).AddMinutes(1));

        var retried = await OkAsync(await CallAsync<RetryJobs, RetriedJobs>(host, new RetryJobs { Filter = OutageFilter() }));

        retried.Should().BeEquivalentTo(new RetriedJobs {
            Retried = 40, NotRetryable = 0, NewerWaits = 0, RecordedByParent = 0, NotFound = 0, Matched = 40, More = false
        });
        foreach (var id in outage) {
            var job = await host.GetAsync(id);
            job.State.Should().Be(JobState.Waiting);
            job.LastError.Should().BeNull();
        }

        foreach (var id in yesterday) (await host.GetAsync(id)).State.Should().Be(JobState.Failed);
    }

    [Fact]
    public async Task Spec0082_FR010_AJobANewerJobOfItsKeyReplaced_StaysAsItIs_AndIsCountedUnderItsReason() {
        var host = await OperatorHostAsync();
        var failed = await StoreAsync(host, 3, Replace, "failed", Outage, ended: Outage.AddMinutes(1), key: "replace:a",
            singleWaiting: true);
        var others = await StoreAsync(host, 4, Replace, "failed", Outage.AddMinutes(10), ended: Outage.AddMinutes(11),
            key: "replace:b", singleWaiting: true, oneEach: true);
        var newer = await StoreAsync(host, 1, Replace, "waiting", Outage.AddMinutes(30), ended: null, key: "replace:a",
            singleWaiting: true);

        var retried = await OkAsync(await CallAsync<RetryJobs, RetriedJobs>(host,
            new RetryJobs { Filter = new JobFilter { Name = Replace, State = JobState.Failed } }));

        retried.Retried.Should().Be(4, "the four of their own keys wait again");
        retried.NewerWaits.Should().Be(3, "a newer job of their key waits in their place");
        retried.More.Should().BeFalse();
        foreach (var id in failed) (await host.GetAsync(id)).State.Should().Be(JobState.Failed);
        foreach (var id in others) (await host.GetAsync(id)).State.Should().Be(JobState.Waiting);
        (await host.GetAsync(newer[0])).State.Should().Be(JobState.Waiting);
    }

    [Fact]
    public async Task Spec0082_FR011_AChangeByFilter_ChangesAtMostItsLimit_SaysThatMoreMatch_AndGoesOnAfterIt() {
        var host = await OperatorHostAsync();
        var all = await StoreAsync(host, JobsModule.MaxJobsPerChange + 1, Plain, "failed", Outage, ended: Outage.AddHours(1));
        var filter = new JobFilter { Name = Plain, State = JobState.Failed };

        var counted = await OkAsync(await CallAsync<RetryJobs, RetriedJobs>(host,
            new RetryJobs { Filter = filter, CountOnly = true }));
        var first = await OkAsync(await CallAsync<RetryJobs, RetriedJobs>(host, new RetryJobs { Filter = filter }));
        var stillFailed = await host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE state = {"failed"}");
        var rest = await OkAsync(await CallAsync<RetryJobs, RetriedJobs>(host,
            new RetryJobs { Filter = filter, After = first.Next }));

        counted.Matched.Should().Be(JobsModule.MaxJobsPerChange, "a count stops at the limit of a change");
        counted.More.Should().BeTrue();
        first.Retried.Should().Be(JobsModule.MaxJobsPerChange);
        first.Matched.Should().Be(JobsModule.MaxJobsPerChange);
        first.More.Should().BeTrue();
        first.Next.Should().NotBeNull();
        stillFailed.Should().Be(1, "the oldest job is beyond the limit");
        rest.Retried.Should().Be(1);
        rest.More.Should().BeFalse();
        rest.Next.Should().BeNull();
        (await host.GetAsync(all[0])).State.Should().Be(JobState.Waiting);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0165_FR022_AChangeOfManyJobsWhoseCallerGoesAway_RecordsWhatItDid_AndTheNextCallGoesOn(bool retry) {
        using var caller = new CancellationTokenSource();
        var host = await OperatorHostAsync(configure: services => CallObserver.Decorate<IJobs>(services,
            retry ? nameof(IJobs.RetryAsync) : nameof(IJobs.CancelAsync), calls => {
                if (calls == 2) caller.Cancel();
            }));
        await StoreAsync(host, 5, Plain, retry ? "failed" : "waiting", Outage, ended: retry ? Outage.AddMinutes(1) : null);

        var first = await ChangeAsync(null, caller.Token);
        var second = await ChangeAsync(first.Next, Ct);

        (first.Changed, first.Matched, first.More).Should().Be((2, 2, true), "the second was begun, and what is begun is finished");
        (second.Changed, second.Matched, second.More, second.Next).Should().Be((3, 3, false, null));
        _trail.Records.Should().HaveCount(2);
        _trail.Records[0].Outcome.Should().Be(AuditOutcome.Succeeded);
        _trail.Records[0].Details.Should().Contain(retry ? "retried" : "cancelled", "2").And.Contain("matched", "2")
            .And.Contain("more", "true").And.Contain("interrupted", "true");
        _trail.Records[1].Details.Should().NotContainKey("interrupted");

        async Task<(int Changed, int Matched, bool More, string? Next)> ChangeAsync(string? after, CancellationToken ct) {
            var filter = new JobFilter { Name = Plain };
            if (retry) {
                var retried = await OkAsync(await CallAsync<RetryJobs, RetriedJobs>(host, new RetryJobs { Filter = filter, After = after }, ct: ct));
                return (retried.Retried, retried.Matched, retried.More, retried.Next);
            }

            var cancelled = await OkAsync(await CallAsync<CancelJobs, CancelledJobs>(host, new CancelJobs { Filter = filter, After = after }, ct: ct));
            return (cancelled.Cancelled, cancelled.Matched, cancelled.More, cancelled.Next);
        }
    }

    [Fact]
    public async Task Spec0082_FR032_ACountOnlyCall_CountsTheJobsTheChangeWouldLookAt_AndChangesNone() {
        var host = await OperatorHostAsync();
        var failed = await StoreAsync(host, 40, Plain, "failed", Outage, ended: Outage.AddMinutes(1));
        await StoreAsync(host, 3, Plain, "succeeded", Outage, ended: Outage.AddMinutes(1));
        var waiting = await StoreAsync(host, 2, Plain, "waiting", Outage, ended: null);
        var filter = new JobFilter { Name = Plain };

        var retry = await OkAsync(await CallAsync<RetryJobs, RetriedJobs>(host,
            new RetryJobs { Filter = filter, CountOnly = true }));
        var cancel = await OkAsync(await CallAsync<CancelJobs, CancelledJobs>(host,
            new CancelJobs { Filter = filter, CountOnly = true }));
        var empty = await CallAsync<RetryJobs, RetriedJobs>(host, new RetryJobs { Filter = new JobFilter(), CountOnly = true });

        retry.Should().BeEquivalentTo(new RetriedJobs {
            Retried = 0, NotRetryable = 0, NewerWaits = 0, RecordedByParent = 0, NotFound = 0, Matched = 40, More = false
        }, "a retry looks at the failed jobs, not at the succeeded or the waiting ones");
        cancel.Should().BeEquivalentTo(new CancelledJobs {
            Cancelled = 0, StopRequested = 0, AlreadyEnded = 0, NotFound = 0, Matched = 2, More = false
        }, "a cancel looks at the waiting jobs");
        empty.Error.Code.Should().Be(JobsErrors.EmptyFilter, "a count is refused for an empty filter as the change is");
        foreach (var id in failed) (await host.GetAsync(id)).State.Should().Be(JobState.Failed);
        foreach (var id in waiting) (await host.GetAsync(id)).State.Should().Be(JobState.Waiting);
        _trail.Records.Single(static record => record.Action == JobsModule.RetryMany
                                               && record.Outcome == AuditOutcome.Succeeded).Details
            .Should().Contain("countOnly", "true").And.Contain("matched", "40").And.NotContainKey("retried");
    }

    [Fact]
    public async Task Spec0082_FR010_AnEmptyFilter_IsRefused_AndNoJobChanges() {
        var host = await OperatorHostAsync();
        var ids = await StoreAsync(host, 2, Plain, "failed", Outage, ended: Outage.AddMinutes(1));
        var waiting = await StoreAsync(host, 1, Plain, "waiting", Outage, ended: null);

        var retry = await CallAsync<RetryJobs, RetriedJobs>(host, new RetryJobs { Filter = new JobFilter() });
        var cancel = await CallAsync<CancelJobs, CancelledJobs>(host, new CancelJobs { Filter = new JobFilter() });

        foreach (var error in new[] { retry.Error, cancel.Error }) {
            error.Code.Should().Be(JobsErrors.EmptyFilter);
            error.Kind.Should().Be(ErrorKind.Validation);
        }

        retry.IsSuccess.Should().BeFalse();
        cancel.IsSuccess.Should().BeFalse();
        foreach (var id in ids) (await host.GetAsync(id)).State.Should().Be(JobState.Failed);
        (await host.GetAsync(waiting[0])).State.Should().Be(JobState.Waiting);
    }

    [Fact]
    public async Task Spec0082_FR002_AUserWithoutThePermission_IsRefused_AndNoJobChanges() {
        var host = await OperatorHostAsync();
        var ids = await StoreAsync(host, 3, Plain, "failed", Outage, ended: Outage.AddMinutes(1));

        var retryMany = await CallAsync<RetryJobs, RetriedJobs>(host, new RetryJobs { Filter = OutageFilter() }, Viewer);
        var retry = await CallAsync<RetryJob, RetriedJob>(host, new RetryJob { Id = ids[0] }, Viewer);
        var nobody = await CallAsync<ListJobs, JobPage>(host, new ListJobs(), role: "clerk");
        var viewed = await CallAsync<ListJobs, JobPage>(host, new ListJobs(), Viewer);

        retryMany.Error.Kind.Should().Be(ErrorKind.Forbidden);
        retry.Error.Kind.Should().Be(ErrorKind.Forbidden);
        nobody.Error.Kind.Should().Be(ErrorKind.Forbidden, "no role holds a permission of the module until the host grants it");
        viewed.IsSuccess.Should().BeTrue("the set read holds the operations that change nothing");
        foreach (var id in ids) (await host.GetAsync(id)).State.Should().Be(JobState.Failed);
        _trail.Records.Should().Contain(static record => record.Action == JobsModule.RetryMany
                                                         && record.Outcome == AuditOutcome.Denied);
    }

    [Fact]
    public async Task Spec0082_FR012_InATenant_TheOperationsSeeAndChangeOnlyThatTenantsJobs_AndInNoTenantEveryJob() {
        var host = await OperatorHostAsync(tenants: true);
        var mine = await EnqueueInAsync(host, "acme", new PlainJob(Tag()));
        var theirs = await EnqueueInAsync(host, "globex", new PlainJob(Tag()));
        foreach (var job in new[] { mine, theirs }) await StoredJobs.EndAsync(host, job.Id, "failed");

        var listed = await OkAsync(await CallAsync<ListJobs, JobPage>(host, new ListJobs(), tenant: "acme"));
        var other = await CallAsync<GetJob, JobDetails>(host, new GetJob { Id = theirs.Id }, tenant: "acme");
        var retried = await OkAsync(await CallAsync<RetryJobs, RetriedJobs>(host,
            new RetryJobs { Filter = new JobFilter { Name = Plain } }, tenant: "acme"));
        var everyone = await OkAsync(await CallAsync<ListJobs, JobPage>(host, new ListJobs(), Application));

        listed.Items.Select(static job => job.Id).Should().Equal(mine.Id);
        other.Error.Code.Should().Be(JobsErrors.NotFound);
        retried.Retried.Should().Be(1);
        (await host.GetAsync(mine.Id)).State.Should().Be(JobState.Waiting);
        (await host.GetAsync(theirs.Id)).State.Should().Be(JobState.Failed, "a job of another tenant is not changed");
        everyone.Items.Select(static job => job.Id).Should().BeEquivalentTo([mine.Id, theirs.Id]);
    }

    // A person in no tenant

    [Fact]
    public async Task Spec0082_FR047_InNoTenant_EveryOperationButTheListOfSchedules_AsksForThePermissionForAllTenants() {
        var host = await OperatorHostAsync(tenants: true);

        await using var scope = host.CreateScope();
        var refused = await OperationsInNoTenant.RefusedAsync(scope.Services, typeof(JobsModule), JobsErrors.TenantRequired, Ct);

        refused.Should().Equal(OperationsInNoTenant.Of(typeof(JobsModule)).Where(static name => name != JobsModule.ListSchedules));
    }

    [Fact]
    public async Task Spec0082_FR047_ASignInThatNamesNoTenantOrTwo_ReachesNoJob_AndWhoMayReachAllTenantsReachesEvery() {
        var host = await OperatorHostAsync(tenants: true);
        var mine = await EnqueueInAsync(host, "acme", new PlainJob(Tag()));
        var theirs = await EnqueueInAsync(host, "globex", new PlainJob(Tag()));
        foreach (var job in new[] { mine, theirs }) await StoredJobs.EndAsync(host, job.Id, "failed");
        var everyFailed = new RetryJobs { Filter = new JobFilter { Name = Plain } };

        foreach (var claims in new string[][] { [], ["acme", "globex"] }) {
            AppError[] refused = [
                (await CallAsync<ListJobs, JobPage>(host, new ListJobs(), claims: claims)).Error,
                (await CallAsync<GetJob, JobDetails>(host, new GetJob { Id = mine.Id }, claims: claims)).Error,
                (await CallAsync<RetryJobs, RetriedJobs>(host, everyFailed, claims: claims)).Error,
                (await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = "default" }, claims: claims)).Error
            ];
            refused.Should().OnlyContain(static error => error.Kind == ErrorKind.Forbidden && error.Code == JobsErrors.TenantRequired);
            (await CallAsync<ListJobs, JobPage>(host, new ListJobs(), Viewer, claims: claims)).Error.Code.Should().Be(JobsErrors.TenantRequired);
            (await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = "default" }, Viewer, claims: claims)).Error.Code
                .Should().NotBe(JobsErrors.TenantRequired, "the operation's own permission comes first");
        }

        foreach (var job in new[] { mine, theirs }) (await host.GetAsync(job.Id)).State.Should().Be(JobState.Failed);
        _trail.Records.Where(static record => record.Action == JobsModule.RetryMany).Should().HaveCount(2)
            .And.OnlyContain(static record => record.Outcome == AuditOutcome.Denied);

        // One claim is a tenant, and there the permission changes nothing.
        foreach (var role in new[] { Operator, Application }) {
            var listed = await OkAsync(await CallAsync<ListJobs, JobPage>(host, new ListJobs(), role, claims: ["acme"]));
            listed.Items.Select(static job => job.Id).Should().Equal(mine.Id);
            (await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = "default" }, role, claims: ["acme"])).Error.Code
                .Should().Be(JobsErrors.ApplicationWide);
        }

        (await OkAsync(await CallAsync<RetryJobs, RetriedJobs>(host, everyFailed, Application))).Retried.Should().Be(2);
        (await OkAsync(await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = "default" }, Application))).PausedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Spec0082_FR047_AHostWithoutTenants_AsksNobodyForThePermission() {
        var host = await OperatorHostAsync();
        var job = await host.EnqueueAsync(new PlainJob(Tag()));

        await using var scope = host.CreateScope();
        scope.Services.GetService<ITenantContext>().Should().BeNull();
        (await OkAsync(await CallAsync<ListJobs, JobPage>(host, new ListJobs(), Viewer))).Items.Select(static item => item.Id).Should().Equal(job.Id);
        (await OkAsync(await CallAsync<CancelJob, CancelledJob>(host, new CancelJob { Id = job.Id }))).Outcome.Should().Be(JobCancelOutcome.Cancelled);
        (await OkAsync(await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = "default" }))).PausedAt.Should().NotBeNull();
    }

    // An operator looks at one job and stops or restarts it (P1)

    [Fact]
    public async Task Spec0082_FR008_FR027_GetOnAnotherNode_AnswersTheProgressOfARunningJob_AndTheStateItSaved() {
        var host = await OperatorHostAsync(running: true);
        var peer = Peer(host, services => ComposeModule(services, _trail));
        var tag = Tag();
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Script.On(tag, async call => {
            await call.Context.SaveAsync(new JobCursor(4), call.Token);
            await call.Context.ReportAsync(40, "page 4 of 10", call.Token);
            reported.TrySetResult();
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await reported.Task.WaitAsync(Wait.Default, Ct);

        var details = await OkAsync(await CallAsync<GetJob, JobDetails>(peer, new GetJob { Id = job.Id }));
        var listed = await OkAsync(await CallAsync<ListJobs, JobPage>(peer, new ListJobs()));

        details.Job.State.Should().Be(JobState.Running);
        details.Job.Progress!.Percent.Should().Be(40);
        details.Job.Progress.Text.Should().Be("page 4 of 10");
        details.SavedState!.Value.GetProperty("page").GetInt32().Should().Be(4);
        listed.Items.Single().Progress.Should().BeEquivalentTo(details.Job.Progress, "the list answers the progress too");
        Script.Release(tag);
        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
    }

    [Fact]
    public async Task Spec0082_FR008_Get_AnswersNoSavedState_ForAJobThatSavedNone() {
        var host = await OperatorHostAsync();
        var job = await host.EnqueueAsync(new PlainJob(Tag()));

        var details = await OkAsync(await CallAsync<GetJob, JobDetails>(host, new GetJob { Id = job.Id }));

        details.SavedState.Should().BeNull();
        details.Job.Progress.Should().BeNull();
    }

    [Fact]
    public async Task Spec0082_FR008_Get_AnswersWhatTheListShows_AndTheStoredCommand() {
        var host = await OperatorHostAsync();
        var tag = Tag();
        var job = await host.EnqueueAsync(new PlainJob(tag));
        await host.ExecuteAsync(
            $"UPDATE elarion_jobs SET state = {"failed"}, ended_on_utc = {Outage}, error = {Error()} WHERE id = {job.Id}");

        var details = await OkAsync(await CallAsync<GetJob, JobDetails>(host, new GetJob { Id = job.Id }));
        var listed = await OkAsync(await CallAsync<ListJobs, JobPage>(host, new ListJobs()));
        var missing = await CallAsync<GetJob, JobDetails>(host, new GetJob { Id = Guid.CreateVersion7() });

        details.Job.Should().BeEquivalentTo(listed.Items.Single());
        details.Job.State.Should().Be(JobState.Failed);
        details.Command.GetProperty("Tag").GetString().Should().Be(tag);
        details.Command.GetRawText().Should().Be(
            await host.ValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {job.Id}"));
        missing.Error.Code.Should().Be(JobsErrors.NotFound);
        missing.Error.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task Spec0082_FR009_CancelingARunningJob_AnswersStopRequested_AndItEndsAsCancelledWhenItsHandlerStops() {
        var host = await OperatorHostAsync(running: true);
        var tag = Tag();
        Script.On(tag, async call => {
            await Task.Delay(Timeout.Infinite, call.Token);
            return Result.Success();
        });
        var job = await host.EnqueueAsync(new NoTransactionJob(tag));
        await host.WaitForStateAsync(job.Id, JobState.Running);

        var cancelled = await OkAsync(await CallAsync<CancelJob, CancelledJob>(host, new CancelJob { Id = job.Id }));

        cancelled.Outcome.Should().Be(JobCancelOutcome.StopRequested);
        await host.WaitForStateAsync(job.Id, JobState.Cancelled);
    }

    [Fact]
    public async Task Spec0082_FR009_RetryingAFailedJob_MakesItWaitAgain_DueNow() {
        var host = await OperatorHostAsync();
        var ids = await StoreAsync(host, 1, Plain, "failed", Outage, ended: Outage.AddMinutes(1));
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);

        var retried = await OkAsync(await CallAsync<RetryJob, RetriedJob>(host, new RetryJob { Id = ids[0] }));
        var again = await OkAsync(await CallAsync<RetryJob, RetriedJob>(host, new RetryJob { Id = ids[0] }));

        retried.Outcome.Should().Be(JobRetryOutcome.Waiting);
        again.Outcome.Should().Be(JobRetryOutcome.NotRetryable, "it waits already");
        var job = await host.GetAsync(ids[0]);
        job.State.Should().Be(JobState.Waiting);
        job.DueAt.Should().BeOnOrAfter(before);
        job.LastError.Should().BeNull();
    }

    [Fact]
    public async Task Spec0082_FR010_CancelMany_CancelsTheWaitingJobsOfAQueue_AndCountsTheOutcomes() {
        var host = await OperatorHostAsync();
        var mail = await StoreAsync(host, 3, Plain, "waiting", Outage, ended: null, queue: "mail");
        var other = await StoreAsync(host, 2, Plain, "waiting", Outage, ended: null);

        var cancelled = await OkAsync(await CallAsync<CancelJobs, CancelledJobs>(host,
            new CancelJobs { Filter = new JobFilter { Queue = "mail" } }));

        cancelled.Should().BeEquivalentTo(new CancelledJobs {
            Cancelled = 3, StopRequested = 0, AlreadyEnded = 0, NotFound = 0, Matched = 3, More = false
        });
        foreach (var id in mail) (await host.GetAsync(id)).State.Should().Be(JobState.Cancelled);
        foreach (var id in other) (await host.GetAsync(id)).State.Should().Be(JobState.Waiting);
    }

    [Fact]
    public async Task Spec0082_FR006_WithAnAuditTrail_RetryAndCancel_AreRecordedWithTheCallerTheOperationAndTheJobOrFilter() {
        var host = await OperatorHostAsync();
        var failed = await StoreAsync(host, 1, Plain, "failed", Outage, ended: Outage.AddMinutes(1));
        var waiting = await StoreAsync(host, 1, Plain, "waiting", Outage, ended: null);

        await OkAsync(await CallAsync<RetryJob, RetriedJob>(host, new RetryJob { Id = failed[0] }));
        await OkAsync(await CallAsync<CancelJob, CancelledJob>(host, new CancelJob { Id = waiting[0] }));
        await OkAsync(await CallAsync<RetryJobs, RetriedJobs>(host, new RetryJobs { Filter = OutageFilter() }));
        await OkAsync(await CallAsync<ListJobs, JobPage>(host, new ListJobs()));

        _trail.Records.Should().HaveCount(3, "an operation that changes nothing is not recorded");
        var retry = _trail.Records.Single(static record => record.Action == JobsModule.Retry);
        retry.UserId.Should().Be("op-1");
        retry.Module.Should().Be("Jobs");
        retry.ResourceId.Should().Be(failed[0].ToString());
        retry.Outcome.Should().Be(AuditOutcome.Succeeded);
        retry.Details.Should().Contain("outcome", nameof(JobRetryOutcome.Waiting));
        var cancel = _trail.Records.Single(static record => record.Action == JobsModule.Cancel);
        cancel.ResourceId.Should().Be(waiting[0].ToString());
        cancel.Details.Should().Contain("outcome", nameof(JobCancelOutcome.Cancelled));
        var many = _trail.Records.Single(static record => record.Action == JobsModule.RetryMany);
        many.UserId.Should().Be("op-1");
        many.Details.Should().Contain("filter.name", Plain)
            .And.Contain("filter.state", nameof(JobState.Failed))
            .And.Contain("filter.endedFrom", "2026-06-01T14:00:00.0000000+00:00")
            .And.Contain("retried", "0")
            .And.Contain("more", "false");
    }

    // An operator pauses and runs schedules (P1)

    [Fact]
    public async Task Spec0082_FR016_TheScheduleList_HoldsEachScheduleWithItsDefinitionNextTimeLastJobAndPause() {
        var (host, _) = await ScheduledHostAsync();
        await StepAsync(host);

        var list = await OkAsync(await CallAsync<ListSchedules, ScheduleList>(host, new ListSchedules()));

        list.Schedules.Select(static schedule => schedule.Name)
            .Should().Equal("test.other-scheduled", "test.scheduled", "test.third-scheduled");
        list.Schedules.Should().OnlyContain(static schedule => schedule.Every == "1h" && schedule.NextAt != null
                                                               && schedule.LastJobId != null && schedule.PausedAt == null);
    }

    [Fact]
    public async Task Spec0082_FR016_APausedSchedule_StartsNoRunUntilItIsResumed_AndTheListShowsTheNote() {
        var (host, clock) = await ScheduledHostAsync();
        await StepAsync(host);
        await DrainAsync(host);

        var paused = await OkAsync(await CallAsync<PauseSchedule, ScheduleInfo>(host,
            new PauseSchedule { Name = "test.scheduled", Note = "mail server maintenance" }));
        clock.Advance(TimeSpan.FromHours(2));
        await StepAsync(host);
        var whilePaused = await RunsAsync(host, "test.scheduled");
        var list = await OkAsync(await CallAsync<ListSchedules, ScheduleList>(host, new ListSchedules()));
        var resumed = await OkAsync(await CallAsync<ResumeSchedule, ScheduleInfo>(host,
            new ResumeSchedule { Name = "test.scheduled" }));
        var unknown = await CallAsync<PauseSchedule, ScheduleInfo>(host, new PauseSchedule { Name = "test.unknown" });

        paused.PausedAt.Should().NotBeNull();
        paused.PauseNote.Should().Be("mail server maintenance");
        whilePaused.Should().Be(1, "the run from before the pause, and none while paused");
        list.Schedules.Single(static schedule => schedule.Name == "test.scheduled").PauseNote
            .Should().Be("mail server maintenance");
        resumed.PausedAt.Should().BeNull();
        unknown.Error.Code.Should().Be(JobsErrors.ScheduleNotFound);
        _trail.Records.Where(static record => record.Action == JobsModule.PauseSchedule)
            .Should().ContainSingle(static record => record.ResourceId == "test.scheduled"
                                                     && record.Details["note"] == "mail server maintenance");
    }

    [Fact]
    public async Task Spec0082_FR016_RunNow_EnqueuesTheJob_AndLeavesTheScheduleUnchanged() {
        var (host, _) = await ScheduledHostAsync();
        await StepAsync(host);
        await DrainAsync(host);
        var before = await OkAsync(await CallAsync<ListSchedules, ScheduleList>(host, new ListSchedules()));

        var enqueued = await OkAsync(await CallAsync<RunScheduleNow, EnqueuedJob>(host,
            new RunScheduleNow { Name = "test.scheduled" }));
        var after = await OkAsync(await CallAsync<ListSchedules, ScheduleList>(host, new ListSchedules()));

        enqueued.Outcome.Should().Be(EnqueueOutcome.Created);
        (await host.GetAsync(enqueued.Id)).State.Should().Be(JobState.Waiting);
        after.Schedules.Single(static s => s.Name == "test.scheduled").NextAt
            .Should().Be(before.Schedules.Single(static s => s.Name == "test.scheduled").NextAt);
        _trail.Records.Should().ContainSingle(static record => record.Action == JobsModule.RunScheduleNow)
            .Which.Details.Should().Contain("job", enqueued.Id.ToString());
    }

    [Fact]
    public async Task Spec0082_FR037_InAStoreTenantsShare_ATenantCannotPauseResumeOrRunASchedule_NoTenantAndTheSystemScopeCan() {
        var (host, _) = await ScheduledHostAsync(tenants: true);
        const string name = "test.scheduled";

        var pause = await CallAsync<PauseSchedule, ScheduleInfo>(host, new PauseSchedule { Name = name, Note = "acme" },
            tenant: "acme");
        var resume = await CallAsync<ResumeSchedule, ScheduleInfo>(host, new ResumeSchedule { Name = name }, tenant: "acme");
        var runNow = await CallAsync<RunScheduleNow, EnqueuedJob>(host, new RunScheduleNow { Name = name }, tenant: "acme");
        var listedByAcme = await OkAsync(await CallAsync<ListSchedules, ScheduleList>(host, new ListSchedules(),
            tenant: "acme"));
        var runsAfterRefusal = await RunsAsync(host, name);

        foreach (var error in new[] { pause.Error, resume.Error, runNow.Error }) {
            error.Code.Should().Be(JobsErrors.ApplicationWide);
            error.Kind.Should().Be(ErrorKind.Forbidden);
        }

        listedByAcme.Schedules.Single(static schedule => schedule.Name == name).PausedAt
            .Should().BeNull("a tenant's caller changed nothing, and reads the schedules");
        runsAfterRefusal.Should().Be(0);

        var bySystem = await OkAsync(await CallAsync<PauseSchedule, ScheduleInfo>(host,
            new PauseSchedule { Name = name, Note = "system" }, tenant: SystemCaller));
        var byNoTenant = await OkAsync(await CallAsync<PauseSchedule, ScheduleInfo>(host,
            new PauseSchedule { Name = name, Note = "no tenant" }, Application));
        var resumed = await OkAsync(await CallAsync<ResumeSchedule, ScheduleInfo>(host, new ResumeSchedule { Name = name },
            tenant: SystemCaller));
        var ranBySystem = await OkAsync(await CallAsync<RunScheduleNow, EnqueuedJob>(host,
            new RunScheduleNow { Name = name }, tenant: SystemCaller));
        var ranByNoTenant = await OkAsync(await CallAsync<RunScheduleNow, EnqueuedJob>(host,
            new RunScheduleNow { Name = name }, Application));

        bySystem.PauseNote.Should().Be("system");
        byNoTenant.PauseNote.Should().Be("no tenant");
        resumed.PausedAt.Should().BeNull();
        ranBySystem.Outcome.Should().Be(EnqueueOutcome.Created);
        ranByNoTenant.Id.Should().NotBeEmpty();
        (await RunsAsync(host, name)).Should().BePositive("the system scope and a caller in no tenant run the schedule");
        _trail.Records.Where(static record => record.Action == JobsModule.PauseSchedule)
            .Should().Contain(static record => record.Outcome == AuditOutcome.Denied);
    }

    // The module as one unit (FR-004)

    [Fact]
    public async Task Spec0082_FR004_AHostWithoutTheModule_RunsItsJobsAsBefore_AndAnswersNoOperation() {
        var host = await RunningHostAsync();
        var tag = Tag();

        var job = await host.EnqueueAsync(new PlainJob(tag));

        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
        await using var scope = host.CreateScope();
        scope.Services.GetService<IHandler<ListJobs, Result<JobPage>>>().Should().BeNull();
    }

    private static JobFilter OutageFilter() {
        return new JobFilter { Name = Plain, State = JobState.Failed, EndedFrom = Outage, EndedBefore = Outage.AddHours(1) };
    }

    // A node with the module composed as the generated registration composes it, the host's grants (the operator holds
    // every operation, the viewer the reading ones) and the recording trail.
    private async Task<JobTestHost> OperatorHostAsync(bool tenants = false, bool running = false,
        Action<IServiceCollection>? configure = null) {
        var host = await HostAsync(configure: services => {
            if (tenants) services.AddElarionTenantScoping();
            ComposeModule(services, _trail);
            configure?.Invoke(services);
        });
        if (running) await host.StartWorkerAsync();

        return host;
    }

    // The module as a host composes it, with its sets granted; alsoGrant grants those of another module, since the options of
    // the first registration are the host's.
    internal static void ComposeModule(IServiceCollection services, IAuditTrail trail,
        Action<AuthorizationOptions>? alsoGrant = null) {
        JobsModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddElarionAuthorization(grants => {
            grants.Grant(Operator, JobSets.Operate).Grant(Viewer, JobSets.Read).Grant(Application, JobSets.Operate, JobSets.AllTenants);
            alsoGrant?.Invoke(grants);
        });
        services.AddScoped<TestCaller>();
        services.AddScoped<ICurrentUser>(static sp => sp.GetRequiredService<TestCaller>().User);
        services.AddSingleton(trail);
    }

    private async Task<(JobTestHost Host, FakeTimeProvider Clock)> ScheduledHostAsync(bool tenants = false) {
        // A time the store keeps whole, at the start of an hour.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var host = await OperatorHostAsync(tenants, configure: services => {
            services.AddSingleton<TimeProvider>(clock);
            ScheduleStoreTests.AddScheduled<ScheduledJob>(services, "test.scheduled", Hourly<ScheduledJob>());
            ScheduleStoreTests.AddScheduled<OtherScheduledJob>(services, "test.other-scheduled", Hourly<OtherScheduledJob>());
            ScheduleStoreTests.AddScheduled<ThirdScheduledJob>(services, "test.third-scheduled", Hourly<ThirdScheduledJob>());
        });
        return (host, clock);
    }

    private static JobSchedule Hourly<TCommand>() where TCommand : class, ITestJob, new() {
        return new JobSchedule { Every = "1h", CreateCommand = static () => new TCommand() };
    }

    private static Task StepAsync(JobTestHost host) {
        return JobDrain.StartSchedulesAsync(host.Services);
    }

    private static Task DrainAsync(JobTestHost host) {
        return JobDrain.RunAsync(host.Services);
    }

    private static Task<long> RunsAsync(JobTestHost host, string schedule) {
        return host.ValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE schedule_name = {schedule}");
    }

    /// <summary>
    /// Calls an operation through its pipeline as a caller of <paramref name="role"/>, inside <paramref name="tenant"/>
    /// when one is given, or in the system scope for <see cref="JobStoreTestBase.SystemCaller"/>. <paramref name="claims"/> are the
    /// tenants the caller's sign-in names.
    /// </summary>
    private static async Task<Result<TResponse>> CallAsync<TRequest, TResponse>(JobTestHost host, TRequest request,
        string role = Operator, string? tenant = null, CancellationToken? ct = null, params string[] claims) {
        await using var scope = host.CreateScope();
        var caller = scope.Get<TestCaller>();
        caller.Role = role;
        caller.Tenants = claims;
        using var entered = tenant switch {
            null => null,
            SystemCaller => scope.Get<ITenantContext>().SystemScope(),
            _ => scope.Get<ITenantContext>().Scope(tenant)
        };
        // A caller's call: the way in, which asks who may call (spec 0088, FR-006).
        return await scope.Get<IOperation<TRequest, Result<TResponse>>>().HandleAsync(request, ct ?? Ct);
    }

    private static Task<T> OkAsync<T>(Result<T> result) {
        result.IsSuccess.Should().BeTrue(result.IsSuccess ? null : $"{result.Error.Code}: {result.Error.Message}");
        return Task.FromResult(result.Value);
    }

    private static string Error() {
        return """{"kind":"Internal","code":"mail.unavailable","message":"mail server down"}""";
    }

    /// <summary>
    /// Stores <paramref name="count"/> jobs of <paramref name="name"/> in <paramref name="state"/>, one a second from
    /// <paramref name="firstEnqueued"/>, as a node leaves them, and answers their ids, oldest first. A failed one has
    /// tried once and carries an error; <paramref name="oneEach"/> gives each its own key, suffixed by its number.
    /// </summary>
    private static async Task<List<Guid>> StoreAsync(JobTestHost host, int count, string name, string state,
        DateTimeOffset firstEnqueued, DateTimeOffset? ended, string? key = null, string queue = "default",
        bool singleWaiting = false, bool oneEach = false) {
        var command = JsonSerializer.Serialize(new PlainJob("stored"), TestJobsJsonContext.Default.PlainJob);
        var stored = Enumerable.Range(0, count).Select(index => {
            var enqueued = firstEnqueued.AddSeconds(index);
            return new StoredJob(Guid.CreateVersion7(enqueued), state, enqueued) {
                Name = name, Key = oneEach ? $"{key}{index}" : key, Queue = queue, Command = command, OneWaiting = singleWaiting,
                EndedAt = ended, Error = state == "failed" ? Error() : null
            };
        }).ToList();
        await StoredJobs.AddAsync(host, stored);
        return [.. stored.Select(static job => job.Id)];
    }

    /// <summary>The caller of one call: a signed-in user of the role the test names, in no tenant unless it says otherwise.</summary>
    internal sealed class TestCaller(Elarion.Abstractions.Authorization.IPermissionGrants grants) {
        public string Role { get; set; } = Operator;

        /// <summary>The tenants the sign-in names.</summary>
        public IReadOnlyList<string> Tenants { get; set; } = [];

        public ICurrentUser User => new FakeCurrentUser {
            UserId = "op-1", IsAuthenticated = true, Roles = [Role], Grants = grants,
            Claims = [.. Tenants.Select(static tenant => ("tenant", tenant))]
        };
    }
}

/// <summary>An audit trail that keeps what it is given.</summary>
internal sealed class RecordingAuditTrail : IAuditTrail {
    private readonly System.Collections.Concurrent.ConcurrentQueue<AuditRecord> _records = new();

    public IReadOnlyList<AuditRecord> Records => [.. _records];

    public ValueTask<AuditRecordDurability> RecordAsync(Func<AuditRecord> buildRecord, CancellationToken cancellationToken) {
        _records.Enqueue(buildRecord());
        return ValueTask.FromResult(AuditRecordDurability.Durable);
    }

    public ValueTask RecordDetachedAsync(AuditRecord record, CancellationToken cancellationToken) {
        _records.Enqueue(record);
        return ValueTask.CompletedTask;
    }
}

/// <summary>The operations of the module Jobs on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobOperationsTests(PostgreSqlJobStoreFixture fixture)
    : JobOperationsTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>The operations of the module Jobs on SQLite.</summary>
public sealed class SqliteJobOperationsTests(SqliteJobStoreFixture fixture)
    : JobOperationsTests(fixture), IClassFixture<SqliteJobStoreFixture>;
