using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Jobs;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// Handing a command out to every tenant (spec 0070, FR-011 to FR-013): a job across tenants enqueues it once in each
/// active tenant, as an ordinary job there; a tenant that fails does not stop the others; the same command handed out
/// again by the same job, in any attempt and after a run by hand, adds no second job in a tenant, whatever state the first
/// is in; outside a job across tenants the call throws.
/// </summary>
/// <remarks>
/// A death of the job in the middle of a hand-out is modelled by an attempt whose hand-out is cancelled after the k-th
/// tenant, one tenant at a time: it leaves the stores as a process that died there leaves them, the jobs of the first k
/// tenants committed and no other, and the job runs again with the same id.
/// </remarks>
public abstract class HandOutTests : IAsyncDisposable {
    private const string Inner = "test.no-transaction";

    private static readonly string[] Three = ["t0", "t1", "t2"];

    private readonly List<TenantHost> _hosts = [];
    private readonly HandOutHook _hook = new();

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected JobScript Script { get; } = new();

    protected abstract bool IsPostgreSql { get; }

    /// <summary>Skips the test when the database is not there.</summary>
    protected abstract void SkipUnlessAvailable();

    /// <summary>A fresh catalog.</summary>
    protected abstract Task<string> CatalogAsync();

    /// <summary>The store per tenant on <paramref name="catalog"/>.</summary>
    protected abstract void AddStores(IServiceCollection services, string catalog,
        Action<TenantStoreOptions>? configure = null);

    [Fact]
    public async Task Spec0070_FR011_AHandOut_GivesEveryActiveTenantOneJob_ThatRunsInsideTheTenant() {
        var host = await HostAsync(Three);
        var tag = Tag();
        var inner = Tag();
        Script.On(inner, static _ => Task.FromResult(Result.Success()));
        IReadOnlyList<TenantJob>? handedOut = null;
        Script.On(tag, async call => {
            handedOut = await TenantJobsOf(call).EnqueueInEachAsync(new NoTransactionJob(inner),
                cancellationToken: call.Token);
            return Result.Success();
        });

        var job = await EnqueueAsync(host, null, new AcrossJob(tag));
        await RunOwnAsync(host, job.Id, JobState.Succeeded);

        handedOut!.Select(static t => t.TenantId).Should().Equal(Three);
        handedOut!.Should().AllSatisfy(static t => t.Job.Outcome.Should().Be(EnqueueOutcome.Created));
        foreach (var tenant in Three) {
            (await TenantCountAsync(host, tenant, Inner)).Should().Be(1);
            (await InfoAsync(host, tenant, handedOut!.Single(t => t.TenantId == tenant).Job.Id))!.State
                .Should().Be(JobState.Waiting);
        }

        // An ordinary job of the tenant: it runs inside it, from its store.
        await DrainTenantAsync(host, "t1");
        Script.CallsOf(inner).Should().ContainSingle().Which.TenantId.Should().Be("t1");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Spec0070_FR012_AJobThatDiesAfterSomeTenants_GivesTheOthersTheirJob_AndTheFirstOnesNone(int done) {
        var host = await HostAsync(Three);
        var tag = Tag();
        var command = new NoTransactionJob(Tag());
        var runs = 0;
        IReadOnlyList<TenantJob>? second = null;
        Script.On(tag, async call => {
            var tenants = TenantJobsOf(call);
            if (Interlocked.Increment(ref runs) == 1) {
                await DieAfterAsync(done, token => tenants.EnqueueInEachAsync(command,
                    new TenantJobsOptions { MaxConcurrency = 1 }, token), call.Token);
                throw new InvalidOperationException("The process died after the hand-out.");
            }

            second = await tenants.EnqueueInEachAsync(command, cancellationToken: call.Token);
            return Result.Success();
        });

        var job = await EnqueueAsync(host, null, new AcrossRetryJob(tag));
        (await RunOwnAsync(host, job.Id, JobState.Succeeded)).Attempts.Should().Be(2);

        second!.Select(static t => t.Job.Outcome).Should().Equal(Three.Select((_, index) =>
            index < done ? EnqueueOutcome.AlreadyEnqueued : EnqueueOutcome.Created));
        foreach (var tenant in Three) (await TenantCountAsync(host, tenant, Inner)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0070_FR012_ATenantsJobThatEndedBeforeTheNextRun_GetsNoSecond() {
        var host = await HostAsync(Three);
        var tag = Tag();
        var inner = Tag();
        Script.On(inner, static _ => Task.FromResult(Result.Success()));
        var command = new NoTransactionJob(inner);
        var runs = 0;
        IReadOnlyList<TenantJob>? second = null;
        Script.On(tag, async call => {
            var tenants = TenantJobsOf(call);
            if (Interlocked.Increment(ref runs) == 1) {
                await DieAfterAsync(2, token => tenants.EnqueueInEachAsync(command,
                    new TenantJobsOptions { MaxConcurrency = 1 }, token), call.Token);
                return Result.Failure(AppError.Validation("stopped after two tenants", "test.stopped"));
            }

            second = await tenants.EnqueueInEachAsync(command, cancellationToken: call.Token);
            return Result.Success();
        });

        var job = await EnqueueAsync(host, null, new AcrossJob(tag));
        await RunOwnAsync(host, job.Id, JobState.Failed);
        // The jobs of t0 and t1 end before the job runs again: one cancelled, one succeeded.
        var cancelled = await SingleIdAsync(host, "t0", Inner);
        (await CallAsync(host, "t0", jobs => jobs.CancelAsync(cancelled, Ct).AsTask())).Should().Be(JobCancelOutcome.Cancelled);
        var succeeded = await SingleIdAsync(host, "t1", Inner);
        await DrainTenantAsync(host, "t1");
        (await InfoAsync(host, "t1", succeeded))!.State.Should().Be(JobState.Succeeded);

        (await CallAsync(host, null, jobs => jobs.RetryAsync(job.Id, Ct).AsTask())).Should().Be(JobRetryOutcome.Waiting);
        await RunOwnAsync(host, job.Id, JobState.Succeeded);

        second!.Select(static t => (t.TenantId, t.Job.Outcome)).Should().Equal(("t0", EnqueueOutcome.AlreadyEnqueued),
            ("t1", EnqueueOutcome.AlreadyEnqueued), ("t2", EnqueueOutcome.Created));
        second![0].Job.Id.Should().Be(cancelled);
        second![1].Job.Id.Should().Be(succeeded);
        (await InfoAsync(host, "t0", cancelled))!.State.Should().Be(JobState.Cancelled);
        (await InfoAsync(host, "t1", succeeded))!.State.Should().Be(JobState.Succeeded);
        foreach (var tenant in Three) (await TenantCountAsync(host, tenant, Inner)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0070_FR011_ATenantThatFails_LeavesTheOthersTheirJob_TheCallNamesIt_AndTheRetryCompletesIt() {
        var host = await HostAsync(Three);
        var tag = Tag();
        var command = new NoTransactionJob(Tag());
        var runs = 0;
        TenantJobsException? refused = null;
        IReadOnlyList<TenantJob>? second = null;
        Script.On(tag, async call => {
            var tenants = TenantJobsOf(call);
            if (Interlocked.Increment(ref runs) == 1) {
                _hook.Before = static (tenant, _) => tenant == "t1"
                    ? throw new InvalidOperationException("The store of t1 cannot be reached.")
                    : Task.CompletedTask;
                try {
                    await tenants.EnqueueInEachAsync(command, cancellationToken: call.Token);
                }
                catch (TenantJobsException ex) {
                    refused = ex;
                    throw;
                }
                finally {
                    _hook.Before = null;
                }
            }

            second = await tenants.EnqueueInEachAsync(command, cancellationToken: call.Token);
            return Result.Success();
        });

        var job = await EnqueueAsync(host, null, new AcrossRetryJob(tag));
        (await RunOwnAsync(host, job.Id, JobState.Succeeded)).Attempts.Should().Be(2);

        refused!.Failed.Should().ContainSingle().Which.TenantId.Should().Be("t1");
        refused.Failed[0].Error!.Message.Should().Be("The store of t1 cannot be reached.");
        refused.Enqueued.Select(static t => t.TenantId).Should().Equal("t0", "t2");
        refused.Message.Should().Contain("'t1'").And.Contain("cannot be reached");
        refused.InnerException.Should().BeOfType<AggregateException>();
        second!.Select(static t => (t.TenantId, t.Job.Outcome)).Should().Equal(("t0", EnqueueOutcome.AlreadyEnqueued),
            ("t1", EnqueueOutcome.Created), ("t2", EnqueueOutcome.AlreadyEnqueued));
        foreach (var tenant in Three) (await TenantCountAsync(host, tenant, Inner)).Should().Be(1);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("keep")]
    [InlineData("replace")]
    [InlineData("merge")]
    public async Task Spec0070_FR012_EveryWaitingRuleOfTheTenantsJob_TakesTheCommandOnce(string rule) {
        var host = await HostAsync("t0", "t1");
        var waiting = new Dictionary<string, Guid>();
        foreach (var tenant in new[] { "t0", "t1" })
            waiting[tenant] = (await CallAsync(host, tenant, jobs => rule switch {
                "add" => jobs.EnqueueAsync(new PlainJob("pre"), Ct).AsTask(),
                "keep" => jobs.EnqueueAsync(new KeepJob("pre", "k"), Ct).AsTask(),
                "replace" => jobs.EnqueueAsync(new ReplaceJob("pre", "k"), Ct).AsTask(),
                _ => jobs.EnqueueAsync(new MergeJob("pre", "k", ["pre-item"]), Ct).AsTask()
            })).Id;
        var tag = Tag();
        var runs = 0;
        var results = new List<IReadOnlyList<TenantJob>>();
        Script.On(tag, async call => {
            var tenants = TenantJobsOf(call);
            results.Add(await (rule switch {
                "add" => tenants.EnqueueInEachAsync(new PlainJob("handed"), cancellationToken: call.Token),
                "keep" => tenants.EnqueueInEachAsync(new KeepJob("handed", "k"), cancellationToken: call.Token),
                "replace" => tenants.EnqueueInEachAsync(new ReplaceJob("handed", "k"), cancellationToken: call.Token),
                _ => tenants.EnqueueInEachAsync(new MergeJob("handed", "k", ["handed-item"]), cancellationToken: call.Token)
            }));
            return Interlocked.Increment(ref runs) == 1
                ? Result.Failure(AppError.Internal("the first run fails after its hand-out", "test.fail"))
                : Result.Success();
        });

        var job = await EnqueueAsync(host, null, new AcrossRetryJob(tag));
        await RunOwnAsync(host, job.Id, JobState.Succeeded);

        results.Should().HaveCount(2);
        var (first, name, outcome) = rule switch {
            "add" => (results[0], "test.plain", EnqueueOutcome.Created),
            "keep" => (results[0], "test.keep", EnqueueOutcome.Kept),
            "replace" => (results[0], "test.replace", EnqueueOutcome.Replaced),
            _ => (results[0], "test.merge", EnqueueOutcome.Merged)
        };
        first.Should().AllSatisfy(t => t.Job.Outcome.Should().Be(outcome));
        results[1].Should().AllSatisfy(static t => t.Job.Outcome.Should().Be(EnqueueOutcome.AlreadyEnqueued));
        results[1].Select(static t => t.Job.Id).Should().Equal(first.Select(static t => t.Job.Id));
        foreach (var tenant in new[] { "t0", "t1" }) {
            var id = first.Single(t => t.TenantId == tenant).Job.Id;
            if (rule == "add") id.Should().NotBe(waiting[tenant]);
            else id.Should().Be(waiting[tenant]);
            (await TenantCountAsync(host, tenant, name)).Should().Be(rule == "add" ? 2 : 1);
            var stored = await CommandOfAsync(host, tenant, id);
            switch (rule) {
                case "keep":
                    stored.Should().Contain("\"pre\"").And.NotContain("\"handed\"");
                    break;
                case "replace":
                    stored.Should().Contain("\"handed\"").And.NotContain("\"pre\"");
                    break;
                case "merge":
                    // Merged once: the second run did not add the item again.
                    stored.Split("\"handed-item\"").Should().HaveCount(2);
                    stored.Should().Contain("\"pre-item\"");
                    break;
            }
        }
    }

    [Fact]
    public async Task Spec0070_FR012_TwoDifferentCommandsOfOneJob_AreTwoHandOuts_EachOnce() {
        var host = await HostAsync("t0", "t1");
        var tag = Tag();
        var (a, b) = (new NoTransactionJob(Tag()), new NoTransactionJob(Tag()));
        var runs = 0;
        var results = new ConcurrentQueue<IReadOnlyList<TenantJob>>();
        Script.On(tag, async call => {
            var tenants = TenantJobsOf(call);
            results.Enqueue(await tenants.EnqueueInEachAsync(a, cancellationToken: call.Token));
            results.Enqueue(await tenants.EnqueueInEachAsync(b, cancellationToken: call.Token));
            return Interlocked.Increment(ref runs) == 1
                ? Result.Failure(AppError.Internal("the first run fails after its hand-outs", "test.fail"))
                : Result.Success();
        });

        var job = await EnqueueAsync(host, null, new AcrossRetryJob(tag));
        await RunOwnAsync(host, job.Id, JobState.Succeeded);

        var all = results.ToList();
        all.Should().HaveCount(4);
        all[0].Should().AllSatisfy(static t => t.Job.Outcome.Should().Be(EnqueueOutcome.Created));
        all[1].Should().AllSatisfy(static t => t.Job.Outcome.Should().Be(EnqueueOutcome.Created));
        all[2].Should().AllSatisfy(static t => t.Job.Outcome.Should().Be(EnqueueOutcome.AlreadyEnqueued));
        all[3].Should().AllSatisfy(static t => t.Job.Outcome.Should().Be(EnqueueOutcome.AlreadyEnqueued));
        all[2].Select(static t => t.Job.Id).Should().Equal(all[0].Select(static t => t.Job.Id));
        all[3].Select(static t => t.Job.Id).Should().Equal(all[1].Select(static t => t.Job.Id));
        all[0].Select(static t => t.Job.Id).Should().NotIntersectWith(all[1].Select(static t => t.Job.Id));
        foreach (var tenant in new[] { "t0", "t1" }) (await TenantCountAsync(host, tenant, Inner)).Should().Be(2);
    }

    [Fact]
    public async Task Spec0070_FR012_TheJobRunAgainByHand_HandsOutNoSecondJob() {
        var host = await HostAsync("t0", "t1");
        var tag = Tag();
        var command = new NoTransactionJob(Tag());
        var results = new ConcurrentQueue<IReadOnlyList<TenantJob>>();
        Script.On(tag, async call => {
            results.Enqueue(await TenantJobsOf(call).EnqueueInEachAsync(command, cancellationToken: call.Token));
            return results.Count == 1
                ? Result.Failure(AppError.Validation("the report found a problem", "test.problem"))
                : Result.Success();
        });

        var job = await EnqueueAsync(host, null, new AcrossJob(tag));
        await RunOwnAsync(host, job.Id, JobState.Failed);
        (await CallAsync(host, null, jobs => jobs.RetryAsync(job.Id, Ct).AsTask())).Should().Be(JobRetryOutcome.Waiting);
        await RunOwnAsync(host, job.Id, JobState.Succeeded);

        var all = results.ToList();
        all.Should().HaveCount(2);
        all[1].Select(static t => (t.TenantId, t.Job.Id, t.Job.Outcome)).Should().Equal(
            all[0].Select(static t => (t.TenantId, t.Job.Id, EnqueueOutcome.AlreadyEnqueued)));
        foreach (var tenant in new[] { "t0", "t1" }) (await TenantCountAsync(host, tenant, Inner)).Should().Be(1);
    }

    [Fact]
    public async Task Spec0070_FR011_ASuspendedTenant_GetsNoJob() {
        var host = await HostAsync(Three);
        await host.Stores.SuspendAsync("t1", Ct);
        var tag = Tag();
        IReadOnlyList<TenantJob>? handedOut = null;
        Script.On(tag, async call => {
            handedOut = await TenantJobsOf(call).EnqueueInEachAsync(new NoTransactionJob(Tag()),
                cancellationToken: call.Token);
            return Result.Success();
        });

        var job = await EnqueueAsync(host, null, new AcrossJob(tag));
        await RunOwnAsync(host, job.Id, JobState.Succeeded);

        handedOut!.Select(static t => t.TenantId).Should().Equal("t0", "t2");
        await host.Stores.ActivateAsync("t1", Ct);
        (await TenantCountAsync(host, "t1", Inner)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0084_FR005_AHandOut_PutsEveryTenantsJobIntoTheQueueItNames_AndRefusesOneTheJobDoesNotDeclare() {
        var host = await HostAsync("t0", "t1");
        var tag = Tag();
        IReadOnlyList<TenantJob>? handedOut = null;
        Exception? refused = null;
        Script.On(tag, async call => {
            var tenants = TenantJobsOf(call);
            try {
                await tenants.EnqueueInEachAsync(new TierJob(Tag()), new TenantJobsOptions { Queue = "ocr-premuim" },
                    call.Token);
            }
            catch (ArgumentException ex) {
                refused = ex;
            }

            handedOut = await tenants.EnqueueInEachAsync(new TierJob(Tag()),
                new TenantJobsOptions { Queue = TierJob.Premium }, call.Token);
            return Result.Success();
        });

        var job = await EnqueueAsync(host, null, new AcrossJob(tag));
        await RunOwnAsync(host, job.Id, JobState.Succeeded);

        refused!.Message.Should().Contain("'test.tier'").And.Contain("'ocr-premuim'").And.Contain("'ocr', 'ocr-premium'");
        foreach (var tenant in new[] { "t0", "t1" }) {
            (await TenantCountAsync(host, tenant, "test.tier")).Should().Be(1, "the refused hand-out gave no tenant a job");
            (await InfoAsync(host, tenant, handedOut!.Single(t => t.TenantId == tenant).Job.Id))!.Queue
                .Should().Be(TierJob.Premium);
        }
    }

    [Fact]
    public async Task Spec0070_FR013_OutsideAJob_TheHandOutThrows_SayingWhy() {
        var host = await HostAsync("t0");

        foreach (var tenant in new string?[] { null, "t0" }) {
            await using var scope = host.Enter(tenant);
            var handOut = () => scope.ServiceProvider.GetRequiredService<ITenantJobs>()
                .EnqueueInEachAsync(new NoTransactionJob(Tag()), cancellationToken: Ct);

            (await handOut.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
                .Contain("runs only in a job across tenants").And.Contain("[AcrossTenants]").And.Contain("runs no job");
        }

        (await TenantCountAsync(host, "t0", Inner)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0070_FR013_InATenantsJob_TheHandOutThrows_NamingTheJobAndAcrossTenants() {
        var host = await HostAsync("t0", "t1");
        var tag = Tag();
        var refusals = new ConcurrentQueue<Exception>();
        Script.On(tag, async call => {
            try {
                await TenantJobsOf(call).EnqueueInEachAsync(new PlainJob(Tag()), cancellationToken: call.Token);
            }
            catch (Exception ex) {
                refusals.Enqueue(ex);
            }

            return Result.Success();
        });

        await EnqueueAsync(host, "t0", new NoTransactionJob(tag));
        await DrainTenantAsync(host, "t0");

        refusals.Should().ContainSingle().Which.Should().BeOfType<InvalidOperationException>().Which.Message.Should()
            .Contain($"the job '{Inner}'").And.Contain("[AcrossTenants]");
        (await TenantCountAsync(host, "t1", "test.plain")).Should().Be(0);
    }

    [Fact]
    public async Task Spec0070_FR011_HandingOutAJobAcrossTenants_Throws_NamingIt() {
        var host = await HostAsync("t0");
        var tag = Tag();
        Exception? refused = null;
        Script.On(tag, async call => {
            try {
                await TenantJobsOf(call).EnqueueInEachAsync(new AcrossKeepJob(Tag(), "k"), cancellationToken: call.Token);
            }
            catch (Exception ex) {
                refused = ex;
            }

            return Result.Success();
        });

        var job = await EnqueueAsync(host, null, new AcrossJob(tag));
        await RunOwnAsync(host, job.Id, JobState.Succeeded);

        refused.Should().BeOfType<InvalidOperationException>().Which.Message.Should()
            .Contain("'test.across-keep'").And.Contain("itself a job across tenants");
    }

    [Fact]
    public async Task Spec0070_FR012_ACommandWithASetAndOneWithADictionary_AreTheSameInEveryRun_WhateverTheirOrder() {
        var host = await HostAsync("t0", "t1");
        var tag = Tag();
        var (setTag, mapTag) = (Tag(), Tag());
        var runs = 0;
        var results = new ConcurrentQueue<IReadOnlyList<TenantJob>>();
        Script.On(tag, async call => {
            var tenants = TenantJobsOf(call);
            // Built in another order in each run, as from rows read without an order.
            var first = Interlocked.Increment(ref runs) == 1;
            string[] items = first ? ["b", "a", "c"] : ["c", "a", "b"];
            (string, int)[] counts = first ? [("x", 1), ("y", 2), ("z", 3)] : [("z", 3), ("x", 1), ("y", 2)];
            results.Enqueue(await tenants.EnqueueInEachAsync(new HandOutSetJob(setTag, [.. items]),
                cancellationToken: call.Token));
            results.Enqueue(await tenants.EnqueueInEachAsync(
                new HandOutMapJob(mapTag, counts.ToDictionary(static c => c.Item1, static c => c.Item2)),
                cancellationToken: call.Token));
            return first
                ? Result.Failure(AppError.Internal("the first run fails after its hand-outs", "test.fail"))
                : Result.Success();
        });

        var job = await EnqueueAsync(host, null, new AcrossRetryJob(tag));
        await RunOwnAsync(host, job.Id, JobState.Succeeded);

        var all = results.ToList();
        all.Should().HaveCount(4);
        all.Take(2).SelectMany(static r => r).Should().AllSatisfy(static t => t.Job.Outcome.Should().Be(EnqueueOutcome.Created));
        all.Skip(2).SelectMany(static r => r).Should()
            .AllSatisfy(static t => t.Job.Outcome.Should().Be(EnqueueOutcome.AlreadyEnqueued));
        foreach (var tenant in new[] { "t0", "t1" }) {
            (await TenantCountAsync(host, tenant, SetJob)).Should().Be(1);
            (await TenantCountAsync(host, tenant, MapJob)).Should().Be(1);
        }
    }

    [Fact]
    public async Task Spec0070_FR012_TheStatementsOfAHandOut_InEachTenant_NewAndRepeated() {
        var host = await HostAsync("t0", "t1");
        var tag = Tag();
        var command = new NoTransactionJob(Tag());
        var counter = new TenantStatements(IsPostgreSql, await TenantKeysAsync(host, "t0", "t1"));
        var runs = 0;
        var counted = new List<IReadOnlyDictionary<string, int>>();
        Script.On(tag, async call => {
            counter.Reset();
            using (SqlCommandListeners.Add(counter))
                await TenantJobsOf(call).EnqueueInEachAsync(command, cancellationToken: call.Token);
            counted.Add(counter.Counts);
            return Interlocked.Increment(ref runs) == 1
                ? Result.Failure(AppError.Internal("the first run fails after its hand-out", "test.fail"))
                : Result.Success();
        });

        var job = await EnqueueAsync(host, null, new AcrossRetryJob(tag));
        await RunOwnAsync(host, job.Id, JobState.Succeeded);

        // As an enqueue with a once-key outside a unit of work sends them (spec 0073): the key and the job when it is new,
        // the key alone on PostgreSQL and the key and the read of its job on SQLite when it is repeated. Nothing more.
        counted.Should().HaveCount(2);
        counted[0].Should().BeEquivalentTo(new Dictionary<string, int> { ["t0"] = 2, ["t1"] = 2 });
        var repeated = IsPostgreSql ? 1 : 2;
        counted[1].Should().BeEquivalentTo(new Dictionary<string, int> { ["t0"] = repeated, ["t1"] = repeated });
    }

    [Fact]
    public async Task Spec0070_FR013_AnInstancePerTenant_OffersTheHandOut_AsItOffersTheLoop() {
        SkipUnlessAvailable();
        var catalog = await CatalogAsync();
        var host = TenantHost.Create(services => {
            AddStores(services, catalog, static options => options.Tenant = "t0");
            services.AddLogging();
            JobStoreRegistration.Add(services, StoreHost.Sql, Script);
        });
        _hosts.Add(host);

        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetService<ITenantLoop>().Should().NotBeNull();
        scope.ServiceProvider.GetService<ITenantJobs>().Should().NotBeNull();
    }

    public async ValueTask DisposeAsync() {
        Script.ReleaseAll();
        foreach (var host in _hosts) await host.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private const string SetJob = "test.handout-set";
    private const string MapJob = "test.handout-map";

    // Runs `handOut` one tenant at a time, and ends it as a death would after `done` tenants: the next tenant is not
    // enqueued, and no other. After the last tenant the hand-out completes.
    private async Task DieAfterAsync(int done, Func<CancellationToken, Task> handOut, CancellationToken token) {
        using var died = CancellationTokenSource.CreateLinkedTokenSource(token);
        var seen = 0;
        _hook.Before = (_, enqueue) => {
            if (Interlocked.Increment(ref seen) <= done) return Task.CompletedTask;

            died.Cancel();
            enqueue.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        try {
            await handOut(died.Token);
        }
        catch (OperationCanceledException) when (died.IsCancellationRequested && !token.IsCancellationRequested) {
            // The death after `done` tenants.
        }
        finally {
            _hook.Before = null;
        }
    }

    private async Task<TenantHost> HostAsync(params string[] tenants) {
        SkipUnlessAvailable();
        var catalog = await CatalogAsync();
        var host = TenantHost.Create(services => {
            AddStores(services, catalog);
            services.AddLogging();
            JobStoreRegistration.Add(services, StoreHost.Sql, Script);
            TestJobs.AddAcross(services);
            TestJobs.AddTiers(services);
            HandOutJobs.Add(services);
            // The hand-out compares commands by the canonical options' metadata, as the generated descriptors have it.
            services.ConfigureElarionJson(static options => {
                options.TypeInfoResolvers.Add(TestJobsJsonContext.Default);
                options.TypeInfoResolvers.Add(HandOutJsonContext.Default);
            });
            // Every enqueue in a tenant first asks the test's hook, which fails a tenant or ends a hand-out.
            services.RemoveAll<IJobs>();
            services.AddScoped<IJobs>(sp => new HookedJobs(ActivatorUtilities.CreateInstance<SqlJobs>(sp), sp, _hook));
        });
        _hosts.Add(host);
        await host.MigrateAsync(Ct);
        foreach (var tenant in tenants) await host.Stores.ProvisionAsync(tenant, cancellationToken: Ct);
        return host;
    }

    private static ITenantJobs TenantJobsOf(JobCall call) {
        return call.Services.GetRequiredService<ITenantJobs>();
    }

    private static string Tag() {
        return Guid.CreateVersion7().ToString("N");
    }

    private static async Task<EnqueuedJob> EnqueueAsync<TCommand>(TenantHost host, string? tenant, TCommand command)
        where TCommand : class, ITestJob {
        await using var scope = host.Enter(tenant);
        return await scope.ServiceProvider.GetRequiredService<IJobs>().EnqueueAsync(command, Ct);
    }

    private static async Task<T> CallAsync<T>(TenantHost host, string? tenant, Func<IJobs, Task<T>> call) {
        await using var scope = host.Enter(tenant);
        return await call(scope.ServiceProvider.GetRequiredService<IJobs>());
    }

    private static Task<JobInfo?> InfoAsync(TenantHost host, string? tenant, Guid id) {
        return CallAsync(host, tenant, jobs => jobs.GetAsync(id, Ct).AsTask());
    }

    // Runs the due jobs of the application's own store until the job is in `state`: a failed attempt's retry is due a
    // moment later.
    private static async Task<JobInfo> RunOwnAsync(TenantHost host, Guid id, JobState state) {
        JobInfo? info = null;
        await Wait.UntilAsync(async () => {
            await host.Services.GetRequiredService<JobWorker>()
                .DrainAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), 20, Ct);
            info = await InfoAsync(host, null, id);
            return info?.State == state;
        }, TimeSpan.FromMinutes(1), () => $"the job is {info?.State} after {info?.Attempts} attempt(s): {info?.LastError?.Message}");
        return info!;
    }

    private static Task DrainTenantAsync(TenantHost host, string tenant) {
        return host.Services.GetRequiredService<JobWorker>()
            .DrainAsync(new TenantScopedServices(host.Services, tenant, null), 20, Ct);
    }

    private static async Task<long> TenantCountAsync(TenantHost host, string tenant, string name) {
        await using var scope = host.Enter(tenant);
        return await scope.ServiceProvider.GetRequiredService<ISqlSession>()
            .QueryValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE name = {name}", Ct);
    }

    private static async Task<Guid> SingleIdAsync(TenantHost host, string tenant, string name) {
        await using var scope = host.Enter(tenant);
        return await scope.ServiceProvider.GetRequiredService<ISqlSession>()
            .QueryValueAsync<Guid>($"SELECT id FROM elarion_jobs WHERE name = {name}", Ct);
    }

    private static async Task<string> CommandOfAsync(TenantHost host, string tenant, Guid id) {
        await using var scope = host.Enter(tenant);
        return (await scope.ServiceProvider.GetRequiredService<ISqlSession>()
            .QueryValueAsync<string>($"SELECT command FROM elarion_jobs WHERE id = {id}", Ct))!;
    }

    // What names each tenant's store in a connection string: its database on PostgreSQL, its file on SQLite.
    private static async Task<Dictionary<string, string>> TenantKeysAsync(TenantHost host, params string[] tenants) {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tenant in tenants) keys[tenant] = (await host.Catalog.FindAsync(tenant, Ct))!.Location!;
        return keys;
    }

    // The statements sent to each tenant's store while it is added, from every test of the process.
    private sealed class TenantStatements(bool postgreSql, IReadOnlyDictionary<string, string> keys) : ISqlCommandListener {
        private ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, int> Counts => new Dictionary<string, int>(_counts, StringComparer.Ordinal);

        public void Reset() {
            _counts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        }

        public void OnCommand(System.Data.Common.DbCommand command) {
            // Every test of the process is seen, those on the other database too, and a listener must never throw: a
            // SQLite connection string read by the PostgreSQL builder fails a test that has nothing to do with this one.
            var ours = postgreSql
                ? command.Connection is Npgsql.NpgsqlConnection
                : command.Connection is Microsoft.Data.Sqlite.SqliteConnection;
            if (!ours || command.Connection?.ConnectionString is not { } text) return;

            var store = postgreSql
                ? new Npgsql.NpgsqlConnectionStringBuilder(text).Database
                : new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(text).DataSource;
            foreach (var (tenant, key) in keys)
                if (postgreSql ? store == key : store is not null && store.EndsWith(key, StringComparison.Ordinal))
                    _counts.AddOrUpdate(tenant, 1, static (_, count) => count + 1);
        }
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlHandOutTests(PostgreSqlMigrationsFixture fixture)
    : HandOutTests, IClassFixture<PostgreSqlMigrationsFixture> {
    protected override bool IsPostgreSql => true;

    protected override void SkipUnlessAvailable() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
    }

    protected override Task<string> CatalogAsync() {
        SkipUnlessAvailable();
        return fixture.CreateDatabaseAsync(Ct);
    }

    protected override void AddStores(IServiceCollection services, string catalog,
        Action<TenantStoreOptions>? configure = null) {
        services.AddElarionPostgreSqlTenantStores(catalog, configure);
    }
}

public sealed class SqliteHandOutTests(SqliteMigrationsFixture fixture)
    : HandOutTests, IClassFixture<SqliteMigrationsFixture> {
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "elarion_hand_out_" + Guid.CreateVersion7().ToString("N"));

    protected override bool IsPostgreSql => false;

    protected override void SkipUnlessAvailable() {
    }

    protected override Task<string> CatalogAsync() {
        return Task.FromResult(fixture.CreateConnectionString());
    }

    protected override void AddStores(IServiceCollection services, string catalog,
        Action<TenantStoreOptions>? configure = null) {
        services.AddElarionSqliteTenantStores(catalog, _directory, configure);
    }
}

/// <summary>
/// A host with one database offers no hand-out, as it offers no loop across tenants (spec 0070, FR-013): it has no list of
/// tenants.
/// </summary>
public abstract class HandOutOneDatabaseTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    [Fact]
    public async Task Spec0070_FR013_AHostWithOneDatabase_OffersNoHandOut() {
        var host = await HostAsync(configure: static services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
        });

        await using var scope = host.CreateScope();
        scope.Services.GetService<ITenantJobs>().Should().BeNull();
        scope.Services.GetService<ITenantLoop>().Should().BeNull();
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlHandOutOneDatabaseTests(PostgreSqlJobStoreFixture fixture)
    : HandOutOneDatabaseTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

public sealed class SqliteHandOutOneDatabaseTests(SqliteJobStoreFixture fixture)
    : HandOutOneDatabaseTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>
/// The once-key of a hand-out (spec 0070, FR-012): the same command gives the same key whatever the order of its
/// dictionaries' entries and its sets' elements; a list's order, another command and another job give another; a
/// collection that may be either is refused, so a set's order never hands a command out twice without a word.
/// </summary>
public sealed class TenantHandOutKeyTests {
    private static readonly Guid Parent = Guid.CreateVersion7();

    private static readonly JsonSerializerOptions Options = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        TypeInfoResolver = HandOutJsonContext.Default
    };

    [Fact]
    public void Spec0070_FR012_ASetsElements_InAnyOrder_GiveOneKey() {
        Key(new HandOutSetJob("t", ["b", "a", "c"])).Should().Be(Key(new HandOutSetJob("t", ["c", "b", "a"])));
        Key(new HandOutSetJob("t", ["a", "b"])).Should().NotBe(Key(new HandOutSetJob("t", ["a", "c"])));
    }

    [Fact]
    public void Spec0070_FR012_AHashedSetOfStrings_InAnyOrder_GivesOneKey() {
        var forward = ImmutableHashSet.CreateRange(StringComparer.Ordinal, ["alpha", "beta", "gamma", "delta"]);
        var other = ImmutableHashSet.CreateRange(StringComparer.OrdinalIgnoreCase, ["delta", "gamma", "beta", "alpha"]);

        Key(new HandOutImmutableSetJob("t", forward)).Should().Be(Key(new HandOutImmutableSetJob("t", other)));
    }

    [Fact]
    public void Spec0070_FR012_ADictionarysEntries_InAnyOrder_GiveOneKey() {
        var forward = new Dictionary<string, int> { ["x"] = 1, ["y"] = 2, ["z"] = 3 };
        var backward = new Dictionary<string, int> { ["z"] = 3, ["y"] = 2, ["x"] = 1 };

        Key(new HandOutMapJob("t", forward)).Should().Be(Key(new HandOutMapJob("t", backward)));
        Key(new HandOutMapJob("t", forward)).Should().NotBe(Key(new HandOutMapJob("t", new Dictionary<string, int> {
            ["x"] = 1, ["y"] = 2, ["z"] = 4
        })));
    }

    [Fact]
    public void Spec0070_FR012_SetsInsideAListOfObjects_AreOrderedToo_AndTheListKeepsItsOrder() {
        HandOutPart[] parts = [new("p", ["b", "a"]), new("q", ["d", "c"])];
        HandOutPart[] same = [new("p", ["a", "b"]), new("q", ["c", "d"])];
        HandOutPart[] swapped = [new("q", ["c", "d"]), new("p", ["a", "b"])];

        Key(new HandOutNestedJob("t", parts)).Should().Be(Key(new HandOutNestedJob("t", same)));
        Key(new HandOutNestedJob("t", parts)).Should().NotBe(Key(new HandOutNestedJob("t", swapped)));
    }

    [Fact]
    public void Spec0070_FR012_AListsOrder_IsPartOfTheCommand() {
        Key(new HandOutListJob("t", ["a", "b"])).Should().NotBe(Key(new HandOutListJob("t", ["b", "a"])));
    }

    [Fact]
    public void Spec0070_FR012_TheKey_NamesTheJobThatHandsOut() {
        var command = new HandOutListJob("t", ["a"]);
        var key = Key(command);

        key.Should().StartWith($"elarion.handout:{Parent:N}:").And.HaveLength("elarion.handout:".Length + 32 + 1 + 64);
        TenantHandOutKey.Of(Guid.CreateVersion7(), Descriptor<HandOutListJob>(), command, Options).Should().NotBe(key);
    }

    [Fact]
    public void Spec0070_FR012_ACollectionThatMayBeAListOrASet_IsRefused_SayingWhatToDeclare() {
        var key = () => Key(new HandOutVagueJob("t", new HashSet<string> { "a" }));

        key.Should().Throw<InvalidOperationException>().Which.Message.Should()
            .Contain("'HandOutVagueJob.items'").And.Contain("IReadOnlyCollection<String>").And.Contain("IReadOnlyList<T>")
            .And.Contain("IReadOnlySet<T>");
    }

    [Fact]
    public void Spec0070_FR012_ACommandWithoutMetadataInTheCanonicalOptions_IsRefused() {
        var key = () => TenantHandOutKey.Of(Parent, Descriptor<HandOutListJob>(), new HandOutListJob("t", []),
            new JsonSerializerOptions { TypeInfoResolver = TestJobsJsonContext.Default });

        key.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("no metadata");
    }

    private static string Key<TCommand>(TCommand command) where TCommand : class, ITestJob {
        return TenantHandOutKey.Of(Parent, Descriptor<TCommand>(), command, Options);
    }

    private static JobDescriptor Descriptor<TCommand>() where TCommand : class, ITestJob {
        return HandOutJobs.Descriptor<TCommand>("test.key");
    }
}

/// <summary>The commands of the hand-out tests, with collections whose order is or is not part of the command.</summary>
public sealed record HandOutSetJob(string Tag, HashSet<string> Items) : ITestJob;

public sealed record HandOutImmutableSetJob(string Tag, ImmutableHashSet<string> Items) : ITestJob;

public sealed record HandOutMapJob(string Tag, Dictionary<string, int> Counts) : ITestJob;

public sealed record HandOutListJob(string Tag, IReadOnlyList<string> Items) : ITestJob;

public sealed record HandOutVagueJob(string Tag, IReadOnlyCollection<string> Items) : ITestJob;

public sealed record HandOutPart(string Name, HashSet<string> Labels);

public sealed record HandOutNestedJob(string Tag, IReadOnlyList<HandOutPart> Parts) : ITestJob;

[JsonSerializable(typeof(HandOutSetJob))]
[JsonSerializable(typeof(HandOutImmutableSetJob))]
[JsonSerializable(typeof(HandOutMapJob))]
[JsonSerializable(typeof(HandOutListJob))]
[JsonSerializable(typeof(HandOutVagueJob))]
[JsonSerializable(typeof(HandOutNestedJob))]
internal sealed partial class HandOutJsonContext : JsonSerializerContext;

/// <summary>
/// The tenants' jobs of the set and the dictionary, registered as the generator registers a job: serialized with the
/// metadata of the canonical options.
/// </summary>
internal static class HandOutJobs {
    public static void Add(IServiceCollection services) {
        TestJobs.Add<HandOutSetJob>(services, "test.handout-set", static d => Shape<HandOutSetJob>(d), transactional: false);
        TestJobs.Add<HandOutMapJob>(services, "test.handout-map", static d => Shape<HandOutMapJob>(d), transactional: false);
    }

    public static JobDescriptor Descriptor<TCommand>(string name) where TCommand : class, ITestJob {
        return Shape<TCommand>(new JobDescriptor {
            Name = name,
            Module = "JobTests",
            HandlerType = typeof(TestJobHandler<TCommand>),
            CommandType = typeof(TCommand),
            Serialize = static (_, _) => throw new InvalidOperationException(),
            Deserialize = static (_, _) => throw new InvalidOperationException(),
            DispatchAsync = static (_, _, _) => throw new InvalidOperationException()
        });
    }

    private static JobDescriptor Shape<TCommand>(JobDescriptor descriptor) where TCommand : class {
        return descriptor with {
            Serialize = static (command, options) => JsonSerializer.Serialize(command, options.GetTypeInfo(typeof(TCommand))),
            Deserialize = static (json, options) => JsonSerializer.Deserialize(json, options.GetTypeInfo(typeof(TCommand)))!
        };
    }
}

/// <summary>What the test's hook does before an enqueue in a tenant: nothing, or fail the tenant, or end a hand-out.</summary>
internal sealed class HandOutHook {
    private volatile Func<string, CancellationToken, Task>? _before;

    public Func<string, CancellationToken, Task>? Before {
        get => _before;
        set => _before = value;
    }
}

/// <summary>The job store's <see cref="IJobs"/>, which asks the test's hook before an enqueue inside a tenant.</summary>
internal sealed class HookedJobs(IJobs inner, IServiceProvider services, HandOutHook hook) : IJobs {
    public ValueTask<EnqueuedJob> EnqueueAsync<TCommand>(TCommand command, CancellationToken ct = default)
        where TCommand : class, ICommand {
        return EnqueueAsync(command, new JobOptions(), ct);
    }

    public async ValueTask<EnqueuedJob> EnqueueAsync<TCommand>(TCommand command, JobOptions options,
        CancellationToken ct = default) where TCommand : class, ICommand {
        if (hook.Before is { } before && services.GetService<ITenantContext>()?.TenantId is { } tenant)
            await before(tenant, ct);

        return await inner.EnqueueAsync(command, options, ct);
    }

    public ValueTask<JobInfo?> GetAsync(Guid id, CancellationToken ct = default) => inner.GetAsync(id, ct);

    public ValueTask<JobCancelOutcome> CancelAsync(Guid id, CancellationToken ct = default) => inner.CancelAsync(id, ct);

    public ValueTask<JobRetryOutcome> RetryAsync(Guid id, CancellationToken ct = default) => inner.RetryAsync(id, ct);

    public ValueTask<JobInfo?> FindWaitingAsync<TCommand>(string key, CancellationToken ct = default)
        where TCommand : class, ICommand => inner.FindWaitingAsync<TCommand>(key, ct);

    public ValueTask<JobInfo?> FindWaitingAsync<TCommand>(Guid key, CancellationToken ct = default)
        where TCommand : class, ICommand => inner.FindWaitingAsync<TCommand>(key, ct);

    public ValueTask<JobInfo?> FindWaitingAsync<TCommand>(long key, CancellationToken ct = default)
        where TCommand : class, ICommand => inner.FindWaitingAsync<TCommand>(key, ct);

    public ValueTask<CancelWaitingOutcome> CancelWaitingAsync<TCommand>(string key, CancellationToken ct = default)
        where TCommand : class, ICommand => inner.CancelWaitingAsync<TCommand>(key, ct);

    public ValueTask<CancelWaitingOutcome> CancelWaitingAsync<TCommand>(Guid key, CancellationToken ct = default)
        where TCommand : class, ICommand => inner.CancelWaitingAsync<TCommand>(key, ct);

    public ValueTask<CancelWaitingOutcome> CancelWaitingAsync<TCommand>(long key, CancellationToken ct = default)
        where TCommand : class, ICommand => inner.CancelWaitingAsync<TCommand>(key, ct);
}
