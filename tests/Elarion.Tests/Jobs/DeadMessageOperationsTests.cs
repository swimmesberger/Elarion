using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.Jobs.Operations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The operations on dead messages (spec 0122) on the real stores, through their pipelines, beside a failed job that none of
/// them may touch.
/// </summary>
public abstract class DeadMessageOperationsTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private const string Mail = "event:orders.mail";
    private const string Ship = "event:orders.ship";
    private const string Events = "events";
    private const string Letters = "letters";

    private static int _sent;

    private readonly RecordingAuditTrail _trail = new();

    [Fact]
    public async Task Spec0122_FR001_FR002_TheDeadMessagesOfEveryQueue_AreListedNewestFirst_AndNoJobAndNoneThatWaits() {
        var host = await OperatorHostAsync();
        var job = await FailedJobAsync(host);
        var mail = await DeadAsync(host, Mail, Events);
        var letter = await DeadAsync(host, Letters, Letters, key: "customer:7");
        await SendAsync(host, new StoredMessage { Id = Guid.CreateVersion7(), Name = Mail, Body = "{}" });

        var page = await OkAsync(await CallAsync<ListDeadMessages, DeadMessagePage>(host, new ListDeadMessages()));

        page.Items.Select(static message => message.Id).Should().Equal(letter, mail);
        page.Items.Should().NotContain(message => message.Id == job);
        page.HasNext.Should().BeFalse();
        page.HasPrevious.Should().BeFalse();
        var first = page.Items[0];
        (first.Name, first.Queue, first.Key, first.Attempts, first.Error?.Code).Should().Be((Letters, Letters, "customer:7", 1, "test.gone"));
        first.EnqueuedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Spec0122_FR001_FR003_TheList_IsReadPageByPage_ForwardAndBack_AndByNameAndQueue() {
        var host = await OperatorHostAsync();
        List<Guid> ids = [];
        for (var i = 0; i < 5; i++) ids.Insert(0, await DeadAsync(host, Mail, Events));
        var ship = await DeadAsync(host, Ship, Events);
        var letter = await DeadAsync(host, Letters, Letters);

        Task<DeadMessagePage> Page(string? after = null, string? before = null) {
            return ListAsync(host, new ListDeadMessages { Filter = new DeadMessageFilter { Name = Mail }, Size = 2, After = after, Before = before });
        }

        var first = await Page();
        var second = await Page(after: first.EndCursor);
        var third = await Page(after: second.EndCursor);
        var back = await Page(before: third.StartCursor);
        var start = await Page(before: back.StartCursor);

        first.Items.Concat(second.Items).Concat(third.Items).Select(static message => message.Id).Should().Equal(ids);
        (first.HasPrevious, first.HasNext, second.HasPrevious, second.HasNext, third.HasPrevious, third.HasNext)
            .Should().Be((false, true, true, true, true, false));
        back.Items.Should().BeEquivalentTo(second.Items, static options => options.WithStrictOrdering());
        start.Items.Should().BeEquivalentTo(first.Items, static options => options.WithStrictOrdering());
        (back.HasPrevious, back.HasNext, start.HasPrevious, start.HasNext).Should().Be((true, true, false, true));

        (await ListAsync(host, new ListDeadMessages { Filter = new DeadMessageFilter { Queue = Letters } })).Items.Single().Id.Should().Be(letter);
        (await ListAsync(host, new ListDeadMessages { Filter = new DeadMessageFilter { Queue = Events, Name = Ship } })).Items.Single().Id.Should().Be(ship);
        (await ListAsync(host, new ListDeadMessages { Filter = new DeadMessageFilter { Queue = Letters, Name = Ship } })).Items.Should().BeEmpty();
        var malformed = await CallAsync<ListDeadMessages, DeadMessagePage>(host, new ListDeadMessages { After = "not-a-cursor" });
        malformed.Error.Code.Should().Be(JobsErrors.MalformedCursor);
    }

    [Fact]
    public async Task Spec0122_FR004_OneMessage_IsReadWithItsBody_AlsoWhenThatIsNoJson() {
        var host = await OperatorHostAsync();
        var dead = await DeadAsync(host, Mail, Events, body: """{"event":{"order":7}}""");
        var text = await DeadAsync(host, Letters, Letters, body: "Dear \"reader\"");

        var details = await OkAsync(await CallAsync<GetDeadMessage, DeadMessageDetails>(host, new GetDeadMessage { Id = dead }));
        var letter = await OkAsync(await CallAsync<GetDeadMessage, DeadMessageDetails>(host, new GetDeadMessage { Id = text }));

        details.Body.GetProperty("event").GetProperty("order").GetInt32().Should().Be(7);
        details.Message.Should().BeEquivalentTo(new { Id = dead, Name = Mail, Queue = Events });
        letter.Body.GetString().Should().Be("Dear \"reader\"");
    }

    [Fact]
    public async Task Spec0122_FR005_ADeadMessage_WaitsAgainWithAllItsAttempts_UnlessANewerOneWaits() {
        var host = await OperatorHostAsync();
        var dead = await DeadAsync(host, Mail, Events);
        var replaced = await DeadAsync(host, Letters, Letters, key: "customer:7", one: OneWaiting.Replace);
        await SendAsync(host, new StoredMessage {
            Id = Guid.CreateVersion7(), Name = Letters, Queue = Letters, Body = "{}", Key = "customer:7", OneWaiting = OneWaiting.Replace,
            DueAt = DateTimeOffset.UtcNow.AddHours(1)
        });

        (await RetryAsync(host, dead)).Should().Be(DeadMessageRetryOutcome.Waiting);
        (await RetryAsync(host, dead)).Should().Be(DeadMessageRetryOutcome.NotDead);
        (await RetryAsync(host, replaced)).Should().Be(DeadMessageRetryOutcome.AnotherWaits);
        (await RetryAsync(host, Guid.CreateVersion7())).Should().Be(DeadMessageRetryOutcome.NotDead);

        var message = await FindAsync(host, dead);
        (message!.State, message.Attempts).Should().Be((MessageState.Waiting, 0));
        (await FindAsync(host, replaced))!.State.Should().Be(MessageState.Dead);
    }

    [Fact]
    public async Task Spec0122_FR005_FR006_OnTheWire_AnOutcome_IsWrittenByItsName() {
        var host = await OperatorHostAsync();
        var json = host.Services.GetRequiredService<IElarionJsonSerialization>();

        JsonSerializer.Serialize(new RetriedDeadMessage { Outcome = DeadMessageRetryOutcome.AnotherWaits }, json.GetTypeInfo<RetriedDeadMessage>())
            .Should().Be("""{"outcome":"AnotherWaits"}""");
        JsonSerializer.Serialize(new RemovedDeadMessage { Outcome = DeadMessageRemoveOutcome.Removed }, json.GetTypeInfo<RemovedDeadMessage>())
            .Should().Be("""{"outcome":"Removed"}""");
    }

    [Fact]
    public async Task Spec0122_FR006_ARemovedMessage_IsGone_AndTheNextOfItsKeyGoesOn_ButOneThatWaitsAgainStays() {
        var host = await OperatorHostAsync();
        var dead = await DeadAsync(host, Letters, Letters, key: "customer:7", inOrder: true);
        var next = Guid.CreateVersion7();
        await SendAsync(host, new StoredMessage { Id = next, Name = Letters, Queue = Letters, Body = "{}", Key = "customer:7", InOrder = true });
        (await FindAsync(host, next))!.State.Should().Be(MessageState.Blocked);
        var again = await DeadAsync(host, Mail, Events);
        await RetryAsync(host, again);

        (await RemoveAsync(host, dead)).Should().Be(DeadMessageRemoveOutcome.Removed);
        (await RemoveAsync(host, dead)).Should().Be(DeadMessageRemoveOutcome.NotDead);
        (await RemoveAsync(host, again)).Should().Be(DeadMessageRemoveOutcome.NotDead);

        (await FindAsync(host, dead)).Should().BeNull();
        (await FindAsync(host, next))!.State.Should().Be(MessageState.Waiting);
        (await FindAsync(host, again))!.State.Should().Be(MessageState.Waiting);
    }

    [Fact]
    public async Task Spec0122_FR007_RetryMany_SendsThoseOfTheFilterAgain_CountsThem_AndRefusesAnEmptyFilter() {
        var host = await OperatorHostAsync();
        for (var i = 0; i < 4; i++) await DeadAsync(host, Mail, Events);
        var other = await DeadAsync(host, Ship, Events);
        var filter = new DeadMessageFilter { Name = Mail };

        var counted = await OkAsync(await CallAsync<RetryDeadMessages, RetriedDeadMessages>(host, new RetryDeadMessages { Filter = filter, CountOnly = true }));
        var retried = await OkAsync(await CallAsync<RetryDeadMessages, RetriedDeadMessages>(host, new RetryDeadMessages { Filter = filter }));
        var empty = await CallAsync<RetryDeadMessages, RetriedDeadMessages>(host, new RetryDeadMessages { Filter = new DeadMessageFilter() });

        counted.Should().Be(new RetriedDeadMessages { Retried = 0, AnotherWaits = 0, NotDead = 0, Matched = 4, More = false });
        retried.Should().Be(new RetriedDeadMessages { Retried = 4, AnotherWaits = 0, NotDead = 0, Matched = 4, More = false });
        empty.Error.Code.Should().Be(JobsErrors.EmptyFilter);
        (await ListAsync(host, new ListDeadMessages())).Items.Single().Id.Should().Be(other);
    }

    [Fact]
    public async Task Spec0122_FR008_AJob_IsNeitherReadNorChanged() {
        var host = await OperatorHostAsync();
        var job = await FailedJobAsync(host);
        (await FindAsync(host, job))!.State.Should().Be(MessageState.Dead, "the test needs the message of a failed job");

        var read = await CallAsync<GetDeadMessage, DeadMessageDetails>(host, new GetDeadMessage { Id = job });
        read.Error.Code.Should().Be(JobsErrors.DeadMessageNotFound);
        (await RetryAsync(host, job)).Should().Be(DeadMessageRetryOutcome.NotDead);
        (await RemoveAsync(host, job)).Should().Be(DeadMessageRemoveOutcome.NotDead);
        await OkAsync(await CallAsync<RetryDeadMessages, RetriedDeadMessages>(host,
            new RetryDeadMessages { Filter = new DeadMessageFilter { Queue = "default" } }));

        (await host.GetAsync(job)).State.Should().Be(JobState.Failed);
        (await FindAsync(host, job))!.State.Should().Be(MessageState.Dead);
    }

    [Fact]
    public async Task Spec0122_FR009_ACallerInATenant_SeesAndChangesItsOwnOnly() {
        var host = await OperatorHostAsync(tenants: true);
        var acme = await DeadAsync(host, Mail, Events, tenant: "acme");
        var globex = await DeadAsync(host, Mail, Events, tenant: "globex");

        (await ListAsync(host, new ListDeadMessages(), "acme")).Items.Single().Id.Should().Be(acme);
        (await ListAsync(host, new ListDeadMessages(), SystemCaller)).Items.Select(static message => message.Id).Should().Equal(globex, acme);
        (await CallAsync<GetDeadMessage, DeadMessageDetails>(host, new GetDeadMessage { Id = globex }, tenant: "acme"))
            .Error.Code.Should().Be(JobsErrors.DeadMessageNotFound);
        (await RemoveAsync(host, globex, "acme")).Should().Be(DeadMessageRemoveOutcome.NotDead);
        (await RetryAsync(host, globex, "acme")).Should().Be(DeadMessageRetryOutcome.NotDead);
        (await RetryAsync(host, acme, "acme")).Should().Be(DeadMessageRetryOutcome.Waiting);
    }

    [Fact]
    public async Task Spec0122_FR010_AViewerReads_AnOperatorChanges_AndEachChangeIsRecorded() {
        var host = await OperatorHostAsync();
        var dead = await DeadAsync(host, Mail, Events);

        (await CallAsync<ListDeadMessages, DeadMessagePage>(host, new ListDeadMessages(), JobOperationsTests.Viewer)).IsSuccess.Should().BeTrue();
        (await CallAsync<GetDeadMessage, DeadMessageDetails>(host, new GetDeadMessage { Id = dead }, JobOperationsTests.Viewer)).IsSuccess.Should().BeTrue();
        (await CallAsync<RetryDeadMessage, RetriedDeadMessage>(host, new RetryDeadMessage { Id = dead }, JobOperationsTests.Viewer))
            .Error.Kind.Should().Be(ErrorKind.Forbidden);
        (await CallAsync<RemoveDeadMessage, RemovedDeadMessage>(host, new RemoveDeadMessage { Id = dead }, JobOperationsTests.Viewer))
            .Error.Kind.Should().Be(ErrorKind.Forbidden);
        (await RetryAsync(host, dead)).Should().Be(DeadMessageRetryOutcome.Waiting);

        var record = _trail.Records.Single(static record => record.Action == JobsModule.RetryDeadMessage && record.ResourceId != null
                                                            && record.Details.ContainsKey("outcome"));
        record.ResourceId.Should().Be(dead.ToString());
        record.Details["outcome"].Should().Be("Waiting");
    }

    private Task<JobTestHost> OperatorHostAsync(bool tenants = false) {
        return HostAsync(configure: services => {
            if (tenants) {
                services.AddSingleton<ITenantResolver, NoTenantResolver>();
                services.AddElarionTenantScoping();
            }

            TestJobs.AddOrdered(services);
            services.AddSingleton<IQueueHandlerSource, Consumers>();
            JobOperationsTests.ComposeModule(services, _trail);
        });
    }

    private static async Task<Guid> DeadAsync(JobTestHost host, string name, string queue, string? key = null, string body = "{}",
        bool inOrder = false, OneWaiting one = OneWaiting.No, string? tenant = null) {
        // One that waits at most cannot be sent with a failure: it dies below.
        var message = new StoredMessage {
            Id = NextId(), Name = name, Queue = queue, Key = key, Body = body, InOrder = inOrder, OneWaiting = one,
            Failure = one == OneWaiting.No ? AppError.NotFound("no such order", "test.gone") : null
        };
        await SendAsync(host, message, tenant);
        if (one != OneWaiting.No) await host.ExecuteAsync($"UPDATE elarion_queue_messages SET state = 'dead', attempt = 1 WHERE id = {message.Id}");
        return message.Id;
    }

    // Ids of one millisecond are in no order.
    private static Guid NextId() {
        return Guid.CreateVersion7(DateTimeOffset.UtcNow.AddMilliseconds(Interlocked.Increment(ref _sent)));
    }

    private static async Task SendAsync(JobTestHost host, StoredMessage message, string? tenant = null) {
        await using var scope = host.CreateScope();
        using var entered = tenant is null ? null : scope.Get<ITenantContext>().Scope(tenant);
        await scope.Get<IQueueStore>().EnqueueAsync(message, Ct);
    }

    // One of an ordered key, whose message stays in the queue and holds up the later ones; that of another failed job goes.
    private async Task<Guid> FailedJobAsync(JobTestHost host) {
        var tag = Tag();
        Script.On(tag, static _ => Task.FromResult<Result>(AppError.NotFound("no such item", "test.no_item")));
        var id = (await host.EnqueueAsync(new OrderedJob(tag, tag))).Id;
        await JobDrain.RunAsync(host.Services);
        (await host.GetAsync(id)).State.Should().Be(JobState.Failed);
        return id;
    }

    private static async Task<MessageInfo?> FindAsync(JobTestHost host, Guid id) {
        await using var scope = host.CreateScope();
        return (await scope.Get<IQueueStore>().FindAsync([id], Ct)).SingleOrDefault();
    }

    private static async Task<DeadMessagePage> ListAsync(JobTestHost host, ListDeadMessages query, string? tenant = null) {
        return await OkAsync(await CallAsync<ListDeadMessages, DeadMessagePage>(host, query, tenant: tenant));
    }

    private static async Task<DeadMessageRetryOutcome> RetryAsync(JobTestHost host, Guid id, string? tenant = null) {
        return (await OkAsync(await CallAsync<RetryDeadMessage, RetriedDeadMessage>(host, new RetryDeadMessage { Id = id }, tenant: tenant))).Outcome;
    }

    private static async Task<DeadMessageRemoveOutcome> RemoveAsync(JobTestHost host, Guid id, string? tenant = null) {
        return (await OkAsync(await CallAsync<RemoveDeadMessage, RemovedDeadMessage>(host, new RemoveDeadMessage { Id = id }, tenant: tenant))).Outcome;
    }

    private static async Task<Result<TResponse>> CallAsync<TRequest, TResponse>(JobTestHost host, TRequest request,
        string role = JobOperationsTests.Operator, string? tenant = null) {
        await using var scope = host.CreateScope();
        scope.Get<JobOperationsTests.TestCaller>().Role = role;
        using var entered = tenant switch {
            null => null,
            SystemCaller => scope.Get<ITenantContext>().SystemScope(),
            _ => scope.Get<ITenantContext>().Scope(tenant)
        };
        return await scope.Get<IOperation<TRequest, Result<TResponse>>>().HandleAsync(request, Ct);
    }

    private static Task<T> OkAsync<T>(Result<T> result) {
        result.IsSuccess.Should().BeTrue(result.IsSuccess ? null : $"{result.Error.Code}: {result.Error.Message}");
        return Task.FromResult(result.Value);
    }

    // Consumers as the layers on the queue register theirs. No worker runs here, so none is called.
    private sealed class Consumers : IQueueHandlerSource {
        public IReadOnlyList<QueueHandlerDescriptor> Handlers { get; } = [Of(Mail, Events), Of(Ship, Events), Of(Letters, Letters)];

        private static QueueHandlerDescriptor Of(string name, string queue) {
            return new QueueHandlerDescriptor {
                Name = name, Queues = [queue], OpenAsync = static (_, messages, _) => new ValueTask<object>(messages[0].Body),
                DispatchAsync = static (_, _, _) => new ValueTask<AppError?>((AppError?)null)
            };
        }
    }
}

/// <summary>The operations on dead messages on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlDeadMessageOperationsTests(PostgreSqlJobStoreFixture fixture)
    : DeadMessageOperationsTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>The operations on dead messages on SQLite.</summary>
public sealed class SqliteDeadMessageOperationsTests(SqliteJobStoreFixture fixture)
    : DeadMessageOperationsTests(fixture), IClassFixture<SqliteJobStoreFixture>;
