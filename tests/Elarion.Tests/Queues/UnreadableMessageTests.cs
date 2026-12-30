using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Queues;
using Elarion.Jobs;
using Elarion.Queues;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using EnqueueOutcome = Elarion.Abstractions.Queues.EnqueueOutcome;

namespace Elarion.Tests.Queues;

public sealed class SqliteUnreadableMessageTests() : UnreadableMessageScenarios(false);

[Trait("Category", "Integration")]
public sealed class PostgreSqlUnreadableMessageTests() : UnreadableMessageScenarios(true);

/// <summary>
/// While a deployment rolls, a node of the build before finds messages it cannot read (spec 0161, FR-016 to FR-018): they wait
/// for a node that can, use up no attempt, and are dead after an hour.
/// </summary>
public abstract class UnreadableMessageScenarios(bool postgreSql) {
    // The older build cannot read a message with such a number.
    private const int New = 100;
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(5);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly QueueScript _script = new();

    [Fact]
    public async Task Spec0161_FR016_AMessageTheOlderBuildCannotRead_WaitsWithoutAnAttempt_ForANodeOfTheNewer() {
        await using var nodes = await StartAsync();
        var id = (await nodes.SendAsync(new SingleMessage("a", New))).Id;

        var call = Assert.Single(await nodes.OlderRunsAsync());

        Assert.Equal((null, QueueErrors.Unreadable), (call.Request, call.Error?.Code));
        Assert.Empty(_script.Calls);
        var now = nodes.Clock.GetUtcNow();
        var info = await nodes.FindAsync(id);
        Assert.Equal((MessageState.Waiting, 0, now, now + FirstDelay, QueueErrors.Unreadable),
            (info!.State, info.Attempts, info.UnreadableSince, info.DueAt, info.Error?.Code));

        nodes.Clock.Advance(FirstDelay);
        Assert.Null(Assert.Single(await nodes.NewerRunsAsync()).Error);
        Assert.Equal((New, 1), (Assert.Single(_script.Calls).Numbers[0], _script.Calls[0].Attempt));
        Assert.Null(await nodes.FindAsync(id));
    }

    [Fact]
    public async Task Spec0161_FR016_FR018_TheOthersOfABatch_AreHandledTogether_AndOnlyTheUnreadableOnesWait() {
        await using var nodes = await StartAsync();
        await nodes.RunInScopeAsync(async (services, ct) => await services.GetRequiredService<IQueue<BatchMessage>>().EnqueueManyAsync([
            .. Enumerable.Range(0, 10).Select(static number => new BatchMessage("b", number is 3 or 7 ? New + number : number))
        ], ct), cancellationToken: Ct);

        var calls = await nodes.OlderRunsAsync();

        Assert.Equal([(10, QueueErrors.Unreadable), (8, null)], calls.Select(static call => (call.Ids.Count, call.Error?.Code)));
        Assert.Equal([0, 1, 2, 4, 5, 6, 8, 9], Assert.Single(_script.Calls).Numbers.Order());
        Assert.All(await nodes.MessagesAsync("tests.batch"), static info => Assert.Equal((MessageState.Waiting, 0), (info.State, info.Attempts)));

        nodes.Clock.Advance(FirstDelay);
        Assert.Single(await nodes.NewerRunsAsync());
        Assert.Equal([New + 3, New + 7], _script.Calls[1].Numbers.Order());
        Assert.Empty(await nodes.MessagesAsync("tests.batch"));
    }

    [Fact]
    public async Task Spec0161_FR018_TheLaterMessagesOfItsKey_WaitBehindIt_AndTheOrderStays() {
        await using var nodes = await StartAsync();
        await nodes.SendAsync(new OrderedMessage("k", New));
        await nodes.SendAsync(new OrderedMessage("k", 2));
        await nodes.SendAsync(new OrderedMessage("other", 3));

        await nodes.OlderRunsAsync();
        Assert.Equal([3], _script.Calls.SelectMany(static call => call.Numbers));

        nodes.Clock.Advance(FirstDelay);
        await nodes.NewerRunsAsync();
        Assert.Equal([3, New, 2], _script.Calls.SelectMany(static call => call.Numbers));
    }

    [Fact]
    public async Task Spec0161_FR017_AMessageNobodyCouldReadForAnHour_IsDead_AndAnOperatorTriesItAgain() {
        await using var nodes = await StartAsync();
        var id = (await nodes.SendAsync(new SingleMessage("a", New))).Id;
        var sent = nodes.Clock.GetUtcNow();
        var tries = 0;
        while (await nodes.FindAsync(id) is { State: MessageState.Waiting } waiting) {
            Assert.InRange(waiting.DueAt - nodes.Clock.GetUtcNow(), TimeSpan.Zero, TimeSpan.FromMinutes(1));
            nodes.Clock.SetUtcNow(waiting.DueAt);
            tries += (await nodes.OlderRunsAsync()).Count;
        }

        var dead = await nodes.FindAsync(id);
        Assert.Equal((MessageState.Dead, QueueErrors.Unreadable, sent), (dead!.State, dead.Error?.Code, dead.UnreadableSince));
        Assert.InRange(nodes.Clock.GetUtcNow() - sent, TimeSpan.FromHours(1), TimeSpan.FromMinutes(62));
        Assert.InRange(tries, 60, 70);
        Assert.Empty(_script.Calls);

        Assert.Equal(MessageChange.Made, await nodes.InAsync(services => services.GetRequiredService<IQueueStore>().RetryAsync(id, Ct).AsTask()));
        Assert.Null((await nodes.FindAsync(id))!.UnreadableSince);
        await nodes.NewerRunsAsync();
        Assert.Equal((New, 1), (Assert.Single(_script.Calls).Numbers[0], _script.Calls[0].Attempt));
    }

    [Fact]
    public async Task Spec0161_FR017_ANodeThatReadsIt_EndsTheHour_AlsoWhenItsHandlerFails() {
        await using var nodes = await StartAsync();
        _script.Behavior = static _ => Task.FromResult(Result.Failure(AppError.Internal("busy", "test.busy")));
        var id = (await nodes.SendAsync(new SingleMessage("a", New))).Id;
        await nodes.OlderRunsAsync();
        nodes.Clock.Advance(FirstDelay);

        await nodes.NewerRunsAsync();

        var info = await nodes.FindAsync(id);
        Assert.Equal((MessageState.Waiting, 1, null, "test.busy"), (info!.State, info.Attempts, info.UnreadableSince, info.Error?.Code));
    }

    [Fact]
    public async Task Spec0161_FR016_AReplacedMessage_IsReadAgainAtOnce() {
        await using var nodes = await StartAsync();
        var id = (await nodes.SendAsync(new ReplaceMessage("k", New))).Id;
        await nodes.OlderRunsAsync();

        Assert.Equal(EnqueueOutcome.Replaced, (await nodes.SendAsync(new ReplaceMessage("k", 2))).Outcome);

        Assert.Null((await nodes.FindAsync(id))!.UnreadableSince);
        await nodes.OlderRunsAsync();
        Assert.Equal([2], Assert.Single(_script.Calls).Numbers);
    }

    [Fact]
    public async Task Spec0161_FR016_AConsumerOutside_GetsTheOthers_AndTheUnreadableOneFromANodeOfTheNewerBuild() {
        await using var nodes = await StartAsync();
        var id = (await nodes.SendAsync(new LabelMessage("a", New))).Id;
        await nodes.SendAsync(new LabelMessage("b", 2));

        Assert.Equal([2], (await TakeAsync(nodes.Older)).Select(static label => label.Message.Number));
        var info = await nodes.FindAsync(id);
        Assert.Equal((MessageState.Waiting, 0, nodes.Clock.GetUtcNow()), (info!.State, info.Attempts, info.UnreadableSince));

        nodes.Clock.Advance(FirstDelay);
        var taken = Assert.Single(await TakeAsync(nodes.Services));
        Assert.Equal((id, New, 1), (taken.Id, taken.Message.Number, taken.Attempt));

        // What the consumer has stays the consumer's, though this node cannot say what it is.
        await using var scope = nodes.Older.CreateAsyncScope();
        var labels = scope.ServiceProvider.GetRequiredService<IOutsideConsumer<LabelMessage>>();
        Assert.Equal([2], (await labels.ListTakenAsync("printers", ct: Ct)).Select(static label => label.Message.Number));
        Assert.Equal("printers", (await nodes.FindAsync(id))!.TakenBy);
        Assert.True((await labels.CompleteAsync(id, "printers", Ct)).IsSuccess);
        Assert.Null(await nodes.FindAsync(id));
    }

    [Fact]
    public async Task Spec0161_FR016_FR017_AJob_WaitsAsAMessageDoes_AndFailsAfterAnHourUnderItsOwnCode() {
        await using var nodes = await StartAsync();
        var first = await EnqueueAsync(nodes, new SettleInvoice.Command("first", New));
        var second = await EnqueueAsync(nodes, new SettleInvoice.Command("second", New));
        await nodes.OlderRunsAsync();
        Assert.All(new[] { await JobAsync(nodes, first), await JobAsync(nodes, second) },
            static job => Assert.Equal((JobState.Waiting, 0), (job.State, job.Attempts)));
        nodes.Clock.Advance(FirstDelay);
        await nodes.InAsync(async services => await services.GetRequiredService<IQueueStore>().MoveAsync(second, nodes.Clock.GetUtcNow() + FirstDelay, Ct));

        await nodes.NewerRunsAsync();
        Assert.Equal((JobState.Succeeded, 1), await JobAsync(nodes, first) is var done ? (done.State, done.Attempts) : default);

        nodes.Clock.Advance(TimeSpan.FromHours(1));
        await nodes.OlderRunsAsync();
        var failed = await JobAsync(nodes, second);
        Assert.Equal((JobState.Failed, JobErrors.Unreadable), (failed.State, failed.LastError?.Code));
        Assert.Equal(["first"], _script.Calls.Select(static call => call.Tag));

        Assert.Equal(JobRetryOutcome.Waiting, await nodes.InAsync(async services => await services.GetRequiredService<IJobs>().RetryAsync(second, Ct)));
        await nodes.NewerRunsAsync();
        Assert.Equal(JobState.Succeeded, (await JobAsync(nodes, second)).State);
    }

    // The message of an exception may quote what is stored, so neither the log nor the error an operator sees has it.
    [Fact]
    public async Task Spec0161_FR016_TheLogAndTheStoredError_NameTheContract_AndNotTheContent() {
        await using var nodes = await StartAsync();
        var single = (await nodes.SendAsync(new SingleMessage("content-1", New))).Id;
        var label = (await nodes.SendAsync(new LabelMessage("content-2", New))).Id;
        var job = await EnqueueAsync(nodes, new SettleInvoice.Command("content-3", New));

        await nodes.OlderRunsAsync();
        await TakeAsync(nodes.Older);

        var said = nodes.Logs.Printed + string.Join('\n', (await nodes.FindAsync(single))!.Error, (await nodes.FindAsync(label))!.Error,
            (await nodes.FindAsync(job))!.Error);
        Assert.DoesNotContain("content-", said);
        Assert.All(new[] { typeof(SingleMessage), typeof(LabelMessage), typeof(SettleInvoice.Command) }, type => {
            Assert.Contains(nodes.Logs.Of(LogLevel.Warning), message => message.EndsWith($"Cannot be read as '{type.FullName}'.", StringComparison.Ordinal));
        });
        // Where it failed is no content.
        Assert.Contains("System.Text.Json.JsonException:", nodes.Logs.Printed);
        nodes.Clock.Advance(TimeSpan.FromHours(1) + FirstDelay);
        await nodes.OlderRunsAsync();
        Assert.DoesNotContain("content-", nodes.Logs.Printed + (await JobAsync(nodes, job)).LastError);
    }

    // ---- Helpers -----------------------------------------------------------------------------------

    private static async Task<IReadOnlyList<TakenMessage<LabelMessage>>> TakeAsync(IServiceProvider node) {
        await using var scope = node.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IOutsideConsumer<LabelMessage>>().TakeAsync("printers", new TakeOptions { Max = 5 }, Ct);
    }

    private static Task<Guid> EnqueueAsync(TwoBuilds nodes, SettleInvoice.Command command) {
        return nodes.InAsync(async services => (await services.GetRequiredService<IJobs>().EnqueueAsync(command, Ct)).Id);
    }

    private static Task<JobInfo> JobAsync(TwoBuilds nodes, Guid id) {
        return nodes.InAsync(async services => (await services.GetRequiredService<IJobs>().GetAsync(id, Ct))!);
    }

    private Task<TwoBuilds> StartAsync() {
        return new TwoBuilds(nameof(UnreadableMessageScenarios), postgreSql, elarion => {
            elarion.DeclareUse(ElarionCapability.Queues);
            elarion.DeclareUse(ElarionCapability.Jobs);
            QueuesPackageDefaults.Register(elarion);
            JobsPackageDefaults.Register(elarion);
            elarion.Services.AddSingleton(_script);
            QueueTestsModuleElarionModuleServices.ConfigureDefaultServices(elarion.Services);
        }, static services => {
            TwoBuilds.CannotRead<SingleMessage>(services, static message => message.Number >= New);
            TwoBuilds.CannotRead<BatchMessage>(services, static message => message.Number >= New);
            TwoBuilds.CannotRead<OrderedMessage>(services, static message => message.Number >= New);
            TwoBuilds.CannotRead<ReplaceMessage>(services, static message => message.Number >= New);
            TwoBuilds.CannotRead<LabelMessage>(services, static message => message.Number >= New);
            TwoBuilds.CannotRead<SettleInvoice.Command>(services, static command => command.Number >= New);
        }).StartAsync();
    }
}
