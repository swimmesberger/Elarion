using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Hosting;
using Elarion.Migrations;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Queues;

public sealed class SqliteOutsideConsumerTests : OutsideConsumerScenarios {
    protected override TestDatabaseServer Server => SqliteTestServer.Default;

    protected override void UseDatabase(IElarionBuilder elarion, ElarionTestDatabase database) {
        elarion.UseSqlite(database.ConnectionString);
    }

    protected override void AddTenantStores(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionSqliteTenantStores(database.ConnectionString, database.TenantDirectory!);
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlOutsideConsumerTests : OutsideConsumerScenarios {
    protected override TestDatabaseServer Server => PostgreSqlTestServer.Default;

    protected override void UseDatabase(IElarionBuilder elarion, ElarionTestDatabase database) {
        elarion.UsePostgreSql(database.ConnectionString);
    }

    protected override void AddTenantStores(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionPostgreSqlTenantStores(database.ConnectionString);
    }
}

/// <summary>
/// Messages that expire, and consumers outside the application (spec 0142, FR-001 to FR-021), by the clock of the test, on each
/// database.
/// </summary>
public abstract class OutsideConsumerScenarios {
    private const string A = "printer-a";
    private const string B = "printer-b";
    private const string LayerName = "layer.out";
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // PostgreSQL keeps microseconds.
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / 10 * 10, TimeSpan.Zero));
    private readonly QueueScript _script = new();
    private readonly ConcurrentQueue<MessageEnd> _ends = new();

    protected abstract TestDatabaseServer Server { get; }
    protected abstract void UseDatabase(IElarionBuilder elarion, ElarionTestDatabase database);
    protected abstract void AddTenantStores(IServiceCollection services, ElarionTestDatabase database);

    // ---- Expiry ------------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0142_FR001_FR002_FR004_AMessageThatDidNotBeginInTime_NeverRuns_AndItsDeadConsumerLearnsIt() {
        await using var host = await StartAsync();
        await SendAsync(host, new ExpiringMessage("a", 1));
        await SendAsync(host, new ExpiringMessage("b", 2), new EnqueueOptions { ExpiresAt = _clock.GetUtcNow() + 5 * Minute });
        Assert.Equal(_clock.GetUtcNow() + Minute, (await InfoAsync(host, "tests.expiring:a")).ExpiresAt);
        _clock.Advance(Minute);

        await host.Queues.RunDueAsync(cancellationToken: Ct);

        Assert.Equal([("expiring", "b", 2), ("expiring.dead", QueueErrors.Expired, 1)],
            _script.Calls.Select(static call => (call.Consumer, call.Tag, call.Numbers[0])).Order());
        Assert.Empty(await host.Queues.MessagesAsync<ExpiringMessage>(Ct));
    }

    [Fact]
    public async Task Spec0142_FR002_AMessageThatWaitsForItsNextAttempt_ExpiresToo_AndOneThatBeganInTime_IsHandledToItsEnd() {
        await using var host = await StartAsync();
        _script.Behavior = call => {
            if (call.Tag == "slow") _clock.Advance(2 * Minute);
            return Task.FromResult<Result>(call.Tag == "fails" ? AppError.Internal("busy") : Result.Success());
        };
        await SendAsync(host, new ExpiringMessage("fails", 1), new EnqueueOptions { ExpiresAt = _clock.GetUtcNow() + TimeSpan.FromMilliseconds(1) });
        Assert.Contains("busy", Assert.Single(await host.Queues.RunDueAsync(cancellationToken: Ct)).Error?.Message);
        _clock.Advance(TimeSpan.FromHours(1));
        await SendAsync(host, new ExpiringMessage("slow", 2));

        await host.Queues.RunDueAsync(cancellationToken: Ct);

        Assert.Equal(1, _script.Calls.Count(static call => call.Tag == "fails"));
        Assert.Equal([1], _script.Calls.Where(static call => call.Consumer == "expiring.dead").Select(static call => call.Numbers[0]));
        Assert.Empty(await host.Queues.MessagesAsync<ExpiringMessage>(Ct));
    }

    [Fact]
    public async Task Spec0142_FR003_AnExpiredMessage_NeverHoldsItsKeyBack() {
        await using var host = await StartAsync();
        var later = new EnqueueOptions { ExpiresAt = _clock.GetUtcNow() + 10 * Minute };
        await SendAsync(host, new ExpiringMessage("a", 1));
        await SendAsync(host, new ExpiringMessage("a", 2), later);
        await SendAsync(host, new ExpiringMessage("a", 3));
        await SendAsync(host, new ExpiringMessage("a", 4), later);
        _clock.Advance(Minute);

        await host.Queues.RunDueAsync(cancellationToken: Ct);

        Assert.Equal([2, 4], _script.Calls.Where(static call => call.Consumer == "expiring").Select(static call => call.Numbers[0]));
        Assert.Equal([1, 3], _script.Calls.Where(static call => call.Consumer == "expiring.dead").Select(static call => call.Numbers[0]).Order());
    }

    [Fact]
    public async Task Spec0142_FR003_ATakeOfAKey_EndsWhatExpiredAtOnce_AndGivesTheNext() {
        await using var host = await StartAsync();
        await SendAsync(host, new LabelMessage(A, 1), new EnqueueOptions { ExpiresAt = _clock.GetUtcNow() + Minute });
        await SendAsync(host, new LabelMessage(A, 2));
        _clock.Advance(Minute);

        Assert.Equal(2, Assert.Single(await TakeAsync(host, A)).Message.Number);
        Assert.Single(await host.Queues.RunDueAsync(cancellationToken: Ct));
        Assert.Equal((QueueErrors.Expired, 1), (_script.Calls[0].Tag, _script.Calls[0].Numbers[0]));
    }

    [Theory]
    [InlineData(1, 5, 5)]
    [InlineData(5, 1, 5)]
    [InlineData(null, 1, null)]
    [InlineData(1, null, null)]
    public async Task Spec0142_FR005_AKeptMessage_HasTheLaterExpiry_AndNoneWhenOneHasNone(int? first, int? second, int? expected) {
        await using var host = await StartAsync();
        var sent = _clock.GetUtcNow();
        await SendAsync(host, new KeepMessage("k", 1), new EnqueueOptions { ExpiresAt = sent + first * Minute });
        Assert.Equal(EnqueueOutcome.Kept, (await SendAsync(host, new KeepMessage("k", 2), new EnqueueOptions { ExpiresAt = sent + second * Minute })).Outcome);

        Assert.Equal(sent + expected * Minute, (await InfoAsync(host, "tests.keep:k")).ExpiresAt);
    }

    [Fact]
    public async Task Spec0142_FR005_AMessageThatReplacesAnother_BringsItsExpiry() {
        await using var host = await StartAsync();
        await SendAsync(host, new SyncMessage("s", 1), new EnqueueOptions { ExpiresAt = _clock.GetUtcNow() + 60 * Minute });
        Assert.Equal(EnqueueOutcome.Replaced, (await SendAsync(host, new SyncMessage("s", 2))).Outcome);

        Assert.Equal(_clock.GetUtcNow() + 10 * Minute, (await InfoAsync(host, "tests.syncs:s")).ExpiresAt);
    }

    [Fact]
    public async Task Spec0142_FR006_AnExpiryBeforeTheMessageIsDue_IsRefused_AndADeadMessageSentAgain_ExpiresNoMore() {
        await using var host = await StartAsync();
        var now = _clock.GetUtcNow();
        await Assert.ThrowsAsync<ArgumentException>(() => SendAsync(host, new LabelMessage(A, 1), new EnqueueOptions { ExpiresAt = now }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            SendAsync(host, new LabelMessage(A, 1), new EnqueueOptions { DueAt = now + 2 * Minute, ExpiresAt = now + Minute }));
        Assert.Empty(await host.Queues.MessagesAsync<LabelMessage>(Ct));

        var id = (await SendAsync(host, new LabelMessage(A, 1), new EnqueueOptions { ExpiresAt = now + Minute })).Id;
        await TakeAsync(host, A);
        Assert.True((await ReportAsync(host, id, A, AppError.BusinessRule("no paper"))).IsSuccess);
        Assert.Equal(MessageChange.Made, await InAsync(host, static (services, id) => services.GetRequiredService<IQueueStore>().RetryAsync(id, Ct), id));
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(id, Assert.Single(await TakeAsync(host, A)).Id);
    }

    // ---- Taking ------------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0142_FR010_FR011_MessagesAreGivenInOrder_OneOfAKeyAtATime_ToOneConsumer() {
        await using var host = await StartAsync();
        for (var number = 1; number <= 3; number++) {
            await SendAsync(host, new LabelMessage(A, number));
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        await SendAsync(host, new LabelMessage(B, 9));

        var taken = await TakeAsync(host, A, null, max: 10);
        Assert.Equal([(A, 1), (B, 9)], taken.Select(static one => (one.Message.Printer, one.Message.Number)));
        Assert.All(taken, one => Assert.Equal((1, _clock.GetUtcNow() + 5 * Minute), (one.Attempt, one.TakenUntil)));
        Assert.Empty(await TakeAsync(host, B, null, max: 10));

        Assert.True((await ReportAsync(host, taken[0].Id, A)).IsSuccess);
        Assert.Equal(2, Assert.Single(await TakeAsync(host, B, A)).Message.Number);
        Assert.Empty(await host.Queues.RunDueAsync(cancellationToken: Ct));
    }

    [Fact]
    public async Task Spec0142_FR010_ATake_IsOfTheKeyAndTheNumberAskedFor_AndOfFormerNames() {
        await using var host = await StartAsync();
        for (var number = 1; number <= 5; number++) await SendAsync(host, new BuildMessage("b", number));
        Assert.Single(await InAsync(host, static (services, _) => services.GetRequiredService<IOutsideConsumer<BuildMessage>>().TakeAsync("agent", ct: Ct), 0));
        Assert.Equal(3, (await InAsync(host, static (services, _) => services.GetRequiredService<IOutsideConsumer<BuildMessage>>()
            .TakeAsync("agent", new TakeOptions { Max = 3 }, Ct), 0)).Count);

        await InAsync(host, static async (services, _) => {
            await services.GetRequiredService<IQueueStore>().EnqueueAsync(new StoredMessage {
                Id = Guid.CreateVersion7(), Name = "tests.labels-before", Body = """{"printer":"printer-a","number":7}""", Key = "tests.labels:" + A, InOrder = true
            }, Ct);
            return 0;
        }, 0);
        Assert.Empty(await TakeAsync(host, B));
        Assert.Equal(7, Assert.Single(await TakeAsync(host, A)).Message.Number);
    }

    [Fact]
    public async Task Spec0142_FR011_AKeyWithoutAnOrder_IsTakenOnceAtATime() {
        await using var host = await StartAsync();
        for (var number = 1; number <= 3; number++) await SendAsync(host, new ScanMessage(1, number));
        await SendAsync(host, new ScanMessage(2, 1));

        var taken = await TakeScansAsync();
        Assert.Equal([1, 2], taken.Select(static one => one.Message.Scanner).Order());
        Assert.Empty(await TakeScansAsync());
        await InAsync(host, static (services, id) => services.GetRequiredService<IOutsideConsumer<ScanMessage>>().CompleteAsync(id, "s", Ct),
            taken.Single(static one => one.Message.Scanner == 1).Id);
        Assert.Equal(1, Assert.Single(await TakeScansAsync()).Message.Scanner);

        Task<IReadOnlyList<TakenMessage<ScanMessage>>> TakeScansAsync() => InAsync(host,
            static (services, _) => services.GetRequiredService<IOutsideConsumer<ScanMessage>>().TakeAsync("s", new TakeOptions { Max = 10 }, Ct), 0);
    }

    [Fact]
    public async Task Spec0142_FR012_WhatIsTaken_IsListedForItsConsumer_AndCountsNoAttempt() {
        await using var host = await StartAsync();
        await SendAsync(host, new LabelMessage(A, 1));
        await SendAsync(host, new LabelMessage(B, 2));
        await TakeAsync(host, A, null, max: 2);

        Assert.Equal([1, 2], (await ListAsync(A)).Select(static one => one.Message.Number).Order());
        Assert.Equal((2, 1), (Assert.Single(await ListAsync(A, B)).Message.Number, (await ListAsync(A, B))[0].Attempt));
        Assert.Empty(await ListAsync(B));

        async Task<IReadOnlyList<TakenMessage<LabelMessage>>> ListAsync(string takenBy, string? key = null) => await InAsync(host,
            static (services, by) => services.GetRequiredService<IOutsideConsumer<LabelMessage>>()
                .ListTakenAsync(by.takenBy, by.key is null ? (MessageKey?)null : by.key, Ct), (takenBy, key));
    }

    // ---- Reporting ---------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0142_FR013_FR014_OnlyWhoTookTheMessage_Reports_AndOnce() {
        await using var host = await StartAsync();
        var id = (await SendAsync(host, new LabelMessage(A, 1))).Id;
        Assert.Equal(QueueErrors.NotTaken, (await ReportAsync(host, id, A)).Error.Code);
        await TakeAsync(host, A);

        Assert.Equal(QueueErrors.NotTaken, (await ReportAsync(host, id, B)).Error.Code);
        Assert.Equal(QueueErrors.NotTaken, (await ExtendAsync(host, id, B)).Error.Code);
        Assert.Equal(QueueErrors.NotTaken, (await InAsync(host,
            static (services, id) => services.GetRequiredService<IOutsideConsumer<BuildMessage>>().CompleteAsync(id, A, Ct), id)).Error.Code);
        Assert.True((await ReportAsync(host, id, A)).IsSuccess);
        Assert.Equal(QueueErrors.NotTaken, (await ReportAsync(host, id, A)).Error.Code);
        Assert.Empty(await host.Queues.MessagesAsync<LabelMessage>(Ct));
    }

    [Fact]
    public async Task Spec0142_FR013_AFailure_WaitsForItsNextAttempt_IsPostponed_OrIsDead_AsAHandlersIs() {
        await using var host = await StartAsync();
        var id = (await SendAsync(host, new LabelMessage(A, 1))).Id;
        await TakeAsync(host, A);
        await ReportAsync(host, id, A, AppError.RetryAfter(10 * Minute, "The printer is warm."));
        var postponed = await InfoAsync(host, "tests.labels:" + A);
        Assert.Equal((MessageState.Waiting, 0, 1, _clock.GetUtcNow() + 10 * Minute),
            (postponed.State, postponed.Attempts, postponed.Postponement!.Count, postponed.DueAt));
        Assert.Equal((null, null), (postponed.TakenBy, postponed.TakenUntil));

        for (var attempt = 1; attempt <= 3; attempt++) {
            Assert.Empty(await TakeAsync(host, A));
            _clock.Advance(TimeSpan.FromHours(1));
            Assert.Equal(attempt, Assert.Single(await TakeAsync(host, A)).Attempt);
            await ReportAsync(host, id, A, AppError.Internal("jam"));
        }

        Assert.Equal(MessageState.Dead, Assert.Single(await host.Queues.MessagesAsync<LabelMessage>(Ct)).State);
        await host.Queues.RunDueAsync(cancellationToken: Ct);
        Assert.Equal("labels.dead", Assert.Single(_script.Calls).Consumer);
    }

    [Fact]
    public async Task Spec0142_FR013_MoreTime_KeepsTheMessage() {
        await using var host = await StartAsync();
        var id = (await SendAsync(host, new LabelMessage(A, 1))).Id;
        await TakeAsync(host, A);
        _clock.Advance(4 * Minute);
        Assert.True((await ExtendAsync(host, id, A)).IsSuccess);
        _clock.Advance(4 * Minute);

        Assert.Empty(await TakeAsync(host, B, A));
        Assert.True((await ReportAsync(host, id, A)).IsSuccess);
    }

    [Fact]
    public async Task Spec0142_FR015_AReportThatIsRolledBack_ChangesNothing() {
        await using var host = await StartAsync();
        var id = (await SendAsync(host, new LabelMessage(A, 1))).Id;
        await InAsync(host, static async (services, _) => {
            await using var undone = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
            Assert.Single(await services.GetRequiredService<IOutsideConsumer<LabelMessage>>().TakeAsync(A, ct: Ct));
            return 0;
        }, 0);
        Assert.Equal(1, Assert.Single(await TakeAsync(host, A)).Attempt);

        await InAsync(host, static async (services, id) => {
            await using var undone = await services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
            Assert.True((await services.GetRequiredService<IOutsideConsumer<LabelMessage>>().CompleteAsync(id, A, Ct)).IsSuccess);
            return 0;
        }, id);
        Assert.True((await ReportAsync(host, id, A)).IsSuccess);
    }

    // ---- Time over, cancel, pause ------------------------------------------------------------------

    [Fact]
    public async Task Spec0142_FR014_FR016_AMessageWhoseTimeIsOver_GoesToTheNext_AndALateReportCountsUntilThen() {
        await using var host = await StartAsync();
        var first = (await SendAsync(host, new LabelMessage(A, 1))).Id;
        await TakeAsync(host, A);
        _clock.Advance(6 * Minute);
        Assert.True((await ReportAsync(host, first, A)).IsSuccess);

        var second = (await SendAsync(host, new LabelMessage(A, 2))).Id;
        await TakeAsync(host, A);
        _clock.Advance(6 * Minute);
        var again = Assert.Single(await TakeAsync(host, B, A));
        Assert.Equal((second, 2), (again.Id, again.Attempt));
        Assert.Equal(QueueErrors.NotTaken, (await ReportAsync(host, second, A)).Error.Code);

        // Lost three times, it is dead, however many attempts are left.
        _clock.Advance(6 * Minute);
        Assert.Equal(second, Assert.Single(await TakeAsync(host, A)).Id);
        _clock.Advance(6 * Minute);
        Assert.Empty(await TakeAsync(host, A));
        Assert.Equal((MessageState.Dead, QueueErrors.Lost),
            (Assert.Single(await host.Queues.MessagesAsync<LabelMessage>(Ct)) is var dead ? dead.State : default, dead.Error!.Code));
    }

    [Fact]
    public async Task Spec0142_FR016_AMessageThatMustNotRunTwice_EndsWhenItsTimeIsOver() {
        await using var host = await StartAsync();
        await SendAsync(host, new BuildMessage("b", 1));
        await InAsync(host, static (services, _) => services.GetRequiredService<IOutsideConsumer<BuildMessage>>().TakeAsync("agent", ct: Ct), 0);
        _clock.Advance(6 * Minute);

        await host.Queues.RunDueAsync(cancellationToken: Ct);

        var dead = Assert.Single(await host.Queues.MessagesAsync<BuildMessage>(Ct));
        Assert.Equal((MessageState.Dead, QueueErrors.Lost), (dead.State, dead.Error!.Code));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Spec0142_FR017_ACancelledMessage_GetsNoMoreTime_AndASuccessStillCounts(bool succeeds) {
        await using var host = await StartAsync();
        var id = await SendToLayerAsync(host, "k");
        await InAsync(host, static (services, _) => services.GetRequiredService<IQueueStore>().TakeAsync(LayerName, A, new TakeOptions(), Ct), 0);
        Assert.Equal(MessageChange.Requested, await InAsync(host, static (services, id) => services.GetRequiredService<IQueueStore>().CancelAsync(id, Ct), id));

        Assert.Equal(QueueErrors.Cancelled,
            (await InAsync(host, static (services, id) => services.GetRequiredService<IQueueStore>().ExtendAsync(id, A, Minute, Ct), id)).Error.Code);
        Assert.True(Assert.Single(await InAsync(host,
            static (services, _) => services.GetRequiredService<IQueueStore>().ListTakenAsync(LayerName, A, ct: Ct), 0)).CancelRequested);
        await InAsync(host, static (services, report) => services.GetRequiredService<IQueueStore>()
            .EndTakenAsync(report.id, A, report.succeeds ? null : AppError.Internal("stopped"), Ct), (id, succeeds));

        Assert.Equal(succeeds ? MessageOutcome.Done : MessageOutcome.Cancelled, Assert.Single(_ends).Outcome);
        Assert.Null(await FindAsync(host, id));
    }

    [Fact]
    public async Task Spec0142_FR018_APausedQueue_GivesNothingOut_ButTakesReports_AndARoleIsRefused() {
        await using var host = await StartAsync();
        var id = (await SendAsync(host, new LabelMessage(A, 1))).Id;
        await SendAsync(host, new LabelMessage(B, 2));
        await TakeAsync(host, A);
        await InAsync(host, static async (services, _) => {
            await services.GetRequiredService<IQueueControl>().PauseAsync("tests.labels", ct: Ct);
            return 0;
        }, 0);

        Assert.Empty(await TakeAsync(host, B));
        Assert.True((await ExtendAsync(host, id, A)).IsSuccess);
        Assert.True((await ReportAsync(host, id, A)).IsSuccess);
        var status = (await InAsync(host, static (services, _) => services.GetRequiredService<IQueueControl>().ListAsync(Ct), 0))
            .Single(static queue => queue.Queue == "tests.labels");
        Assert.True(status.IsConsumed);
        await Assert.ThrowsAsync<ArgumentException>(() => SendAsync(host, new LabelMessage(A, 3), new EnqueueOptions { Role = "printers" }));
    }

    [Fact]
    public async Task Adr0314_AHeldKey_GivesNothingOut_AndTheOthersDo() {
        await using var host = await StartAsync();
        await SendAsync(host, new LabelMessage(A, 1));
        await SendAsync(host, new LabelMessage(B, 2));
        await InAsync(host, static async (services, until) => {
            await services.GetRequiredService<IQueueControl>().HoldKeyAsync("tests.labels", A, until, ct: Ct);
            return 0;
        }, _clock.GetUtcNow() + Minute);

        Assert.Empty(await TakeAsync(host, A));
        Assert.Single(await TakeAsync(host, B));
        _clock.Advance(Minute);
        Assert.Single(await TakeAsync(host, A));
    }

    [Fact]
    public async Task Spec0142_FR002_AMessageExpires_WhileItsQueueIsPaused() {
        await using var host = await StartAsync();
        await SendAsync(host, new ExpiringMessage("a", 1));
        await InAsync(host, static async (services, _) => {
            await services.GetRequiredService<IQueueControl>().PauseAsync("tests.expiring", ct: Ct);
            return 0;
        }, 0);
        _clock.Advance(Minute);

        await host.Queues.RunDueAsync(cancellationToken: Ct);

        Assert.Equal(("expiring.dead", QueueErrors.Expired), Assert.Single(_script.Calls.Select(static call => (call.Consumer, call.Tag))));
    }

    [Fact]
    public async Task Spec0142_FR005_AMergedMessage_TakesTheExpiryOfTheNewOne() {
        await using var host = await StartAsync();
        foreach (var minutes in new int?[] { 5, 2, null }) {
            var expires = minutes is { } count ? _clock.GetUtcNow() + count * Minute : (DateTimeOffset?)null;
            var id = await InAsync(host, async (services, at) => (await services.GetRequiredService<IQueueStore>().MergeAsync(new StoredMessage {
                Id = Guid.CreateVersion7(), Name = LayerName, Body = "body", Key = "m", OneWaiting = OneWaiting.Replace, ExpiresAt = at
            }, static waiting => waiting, Ct)).Id, expires);
            Assert.Equal(expires, (await FindAsync(host, id))!.ExpiresAt);
        }
    }

    [Fact]
    public async Task Spec0142_FR020_AMessageThatIsDueLater_IsBroughtForward() {
        await using var host = await StartAsync();
        await SendAsync(host, new LabelMessage(A, 1), new EnqueueOptions { DueAt = _clock.GetUtcNow() + Minute });
        Assert.Empty(await TakeAsync(host, A));

        Assert.True(await InAsync(host, static (services, _) => services.GetRequiredService<IQueue<LabelMessage>>().BringForwardAsync(A, ct: Ct), 0));

        Assert.Single(await TakeAsync(host, A));
    }

    [Fact]
    public async Task Spec0142_FR019_ATenant_GivesOutItsOwnMessagesOnly() {
        await using var host = new TenantQueuesHost(this);
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        await host.RunInScopeAsync("acme", async (services, ct) =>
            await services.GetRequiredService<IQueue<LabelMessage>>().EnqueueAsync(new LabelMessage(A, 1), ct), cancellationToken: Ct);

        foreach (var (tenant, count) in new[] { ("globex", 0), ("acme", 1) })
            await host.RunInScopeAsync(tenant, async (services, ct) => {
                var taken = await services.GetRequiredService<IOutsideConsumer<LabelMessage>>().TakeAsync(A, new TakeOptions { Key = A }, ct);
                Assert.Equal(count, taken.Count);
                if (count > 0) Assert.True((await services.GetRequiredService<IOutsideConsumer<LabelMessage>>().CompleteAsync(taken[0].Id, A, ct)).IsSuccess);
            }, cancellationToken: Ct);
    }

    // ---- The rest ----------------------------------------------------------------------------------

    [Fact]
    public async Task Spec0142_FR020_AMessageNobodyCanRead_IsDead_AndTheNextIsGiven() {
        await using var host = await StartAsync();
        await InAsync(host, static async (services, _) => {
            await services.GetRequiredService<IQueueStore>().EnqueueAsync(
                new StoredMessage { Id = Guid.CreateVersion7(), Name = "tests.builds", Body = "not json", DueAt = DateTimeOffset.UnixEpoch }, Ct);
            return 0;
        }, 0);
        await SendAsync(host, new BuildMessage("good", 1));

        var taken = await InAsync(host, static (services, _) => services.GetRequiredService<IOutsideConsumer<BuildMessage>>().TakeAsync("agent", ct: Ct), 0);

        Assert.Equal("good", Assert.Single(taken).Message.Tag);
        Assert.Equal(1, await InAsync(host, static async (services, _) =>
            (await services.GetRequiredService<IQueueControl>().ListAsync(Ct)).Single(static queue => queue.Queue == "tests.builds").Waiting, 0));
    }

    [Fact]
    public async Task Spec0142_FR020_ANewerMessageOfItsKey_TakesThePlaceOfOneThatFailed() {
        await using var host = await StartAsync();
        var first = (await SendAsync(host, new SyncMessage("s", 1))).Id;
        await InAsync(host, static (services, _) => services.GetRequiredService<IOutsideConsumer<SyncMessage>>().TakeAsync("site", ct: Ct), 0);
        Assert.Equal(EnqueueOutcome.Added, (await SendAsync(host, new SyncMessage("s", 2))).Outcome);

        Assert.True((await InAsync(host, static (services, id) => services.GetRequiredService<IOutsideConsumer<SyncMessage>>()
            .FailAsync(id, "site", AppError.Internal("busy"), Ct), first)).IsSuccess);

        Assert.Equal(2, Assert.Single(await host.Queues.MessagesAsync<SyncMessage>(Ct)).Message.Number);
    }

    [Fact]
    public async Task Spec0142_FR009_AQueueWithAHandler_GivesNothingOut() {
        await using var host = await StartAsync();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InAsync(host, static (services, _) => services.GetRequiredService<IOutsideConsumer<SingleMessage>>().TakeAsync(A, ct: Ct), 0));
        Assert.Contains("[ConsumedOutside]", error.Message);
    }

    [Fact]
    public async Task Spec0142_FR021_ALayer_TakesByKey_AndLearnsEveryEnd_AndLooksAtTheFirstOfItsKeys() {
        await using var host = await StartAsync();
        var first = await SendToLayerAsync(host, "k", Minute);
        var second = await SendToLayerAsync(host, "k");
        var other = await SendToLayerAsync(host, "other");
        Assert.Equal([first, other], await PeekAsync());

        _clock.Advance(Minute);
        Assert.Equal([second, other], await PeekAsync());
        var taken = Assert.Single(await InAsync(host, static (services, _) => services.GetRequiredService<IQueueStore>()
            .TakeAsync(LayerName, A, new TakeOptions { Key = "k" }, Ct), 0));
        Assert.Equal((second, "body", "k"), (taken.Id, taken.Body, taken.Key));
        Assert.Equal((first, MessageOutcome.Expired, QueueErrors.Expired, 0),
            (Assert.Single(_ends) is var expired ? expired.Id : default, expired.Outcome, expired.Error!.Code, expired.Attempts));

        var info = await FindAsync(host, second);
        Assert.Equal((MessageState.Running, A, taken.TakenUntil), (info!.State, info.TakenBy, info.TakenUntil!.Value));
        Assert.Equal([second, other], await PeekAsync());
        _clock.Advance(6 * Minute);
        await host.Queues.RunDueAsync(cancellationToken: Ct);
        Assert.Equal((second, MessageOutcome.WorkerLost), (_ends.Last().Id, _ends.Last().Outcome));
        Assert.Null(await FindAsync(host, second));

        Task<Guid[]> PeekAsync() => InAsync(host, static async (services, _) => {
            var found = await services.GetRequiredService<IQueueStore>().PeekAsync(LayerName, ["k", "other", "none"], Ct);
            return found.OrderBy(static message => message.Key, StringComparer.Ordinal).Select(static message => message.Id).ToArray();
        }, 0);
    }

    // ---- Helpers -----------------------------------------------------------------------------------

    private static Task<EnqueuedMessage> SendAsync<T>(ElarionTestFixture host, T message, EnqueueOptions? options = null) where T : class {
        return InAsync(host, static (services, send) => services.GetRequiredService<IQueue<T>>().EnqueueAsync(send.message, send.options, Ct),
            (message, options: options ?? new EnqueueOptions()));
    }

    private Task<Guid> SendToLayerAsync(ElarionTestFixture host, string key, TimeSpan? expires = null) {
        return InAsync(host, async (services, send) => (await services.GetRequiredService<IQueueStore>().EnqueueAsync(new StoredMessage {
            Id = Guid.CreateVersion7(), Name = LayerName, Body = "body", Key = send.key, InOrder = true, ExpiresAt = _clock.GetUtcNow() + send.expires
        }, Ct)).Id, (key, expires));
    }

    private static Task<IReadOnlyList<TakenMessage<LabelMessage>>> TakeAsync(ElarionTestFixture host, string printer) {
        return TakeAsync(host, printer, printer);
    }

    private static Task<IReadOnlyList<TakenMessage<LabelMessage>>> TakeAsync(ElarionTestFixture host, string takenBy, string? key, int max = 1) {
        return InAsync(host, static (services, take) => services.GetRequiredService<IOutsideConsumer<LabelMessage>>()
            .TakeAsync(take.takenBy, new TakeOptions { Key = take.key is null ? (MessageKey?)null : take.key, Max = take.max }, Ct), (takenBy, key, max));
    }

    private static Task<Result> ReportAsync(ElarionTestFixture host, Guid id, string takenBy, AppError? error = null) {
        return InAsync(host, static (services, report) => {
            var labels = services.GetRequiredService<IOutsideConsumer<LabelMessage>>();
            return report.error is null ? labels.CompleteAsync(report.id, report.takenBy, Ct) : labels.FailAsync(report.id, report.takenBy, report.error, Ct);
        }, (id, takenBy, error));
    }

    private static Task<Result> ExtendAsync(ElarionTestFixture host, Guid id, string takenBy) {
        return InAsync(host, static (services, by) => services.GetRequiredService<IOutsideConsumer<LabelMessage>>()
            .ExtendAsync(by.id, by.takenBy, TimeSpan.FromMinutes(5), Ct), (id, takenBy));
    }

    private static async Task<MessageInfo> InfoAsync(ElarionTestFixture host, string key) {
        var id = (await InAsync(host, static (services, key) => services.GetRequiredService<ISqlSession>()
            .QueryValueAsync<Guid>($"SELECT id FROM elarion_queue_messages WHERE key = {key}", Ct), key));
        return (await FindAsync(host, id))!;
    }

    private static Task<MessageInfo?> FindAsync(ElarionTestFixture host, Guid id) {
        return InAsync(host, static async (services, id) => (await services.GetRequiredService<IQueueStore>().FindAsync([id], Ct)).SingleOrDefault(), id);
    }

    private static Task<TResult> InAsync<TState, TResult>(ElarionTestFixture host, Func<IServiceProvider, TState, ValueTask<TResult>> call, TState state) {
        return InAsync(host, (services, given) => call(services, given).AsTask(), state);
    }

    // An async lambda fits both; this one takes it.
    [OverloadResolutionPriority(1)]
    private static async Task<TResult> InAsync<TState, TResult>(ElarionTestFixture host, Func<IServiceProvider, TState, Task<TResult>> call, TState state) {
        var result = default(TResult)!;
        await host.RunInScopeAsync(async (services, _) => result = await call(services, state), cancellationToken: Ct);
        return result;
    }

    private async Task<ComposedHost> StartAsync() {
        var host = new ComposedHost(this);
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        return host;
    }

    private void AddTo(IServiceCollection services) {
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(_script);
        QueueTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.AddSingleton(new QueueHandlerDescriptor {
            Name = LayerName, Outside = true, KeepDead = false, RunsAgainWhenLost = false, InOrder = true, ContinueAfterFailure = true, MaxAttempts = 1,
            EndedAsync = (_, end, _) => {
                _ends.Enqueue(end);
                return ValueTask.CompletedTask;
            }
        });
    }

    private sealed class ComposedHost(OutsideConsumerScenarios scenarios) : ElarionTestFixture(scenarios.Server) {
        private IHost? _host;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
            builder.Configuration["Elarion:Queues:RunWorker"] = "false";
            builder.Services.AddLogging();
            builder.Services.AddElarionMigrations(options => options.ApplyOnStartup = false);
            ElarionComposition.Compose(builder, elarion => scenarios.UseDatabase(elarion, database), elarion => {
                QueuesPackageDefaults.Register(elarion);
                scenarios.AddTo(elarion.Services);
                foreach (var job in elarion.Services.Where(static d => d.ImplementationInstance is ElarionCapabilityUse {
                             Capability: ElarionCapability.Jobs
                         }).ToArray())
                    elarion.Services.Remove(job);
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

    private sealed class TenantQueuesHost(OutsideConsumerScenarios scenarios) : TenantStoreTestFixture(scenarios.Server, "acme", "globex") {
        private ServiceProvider? _provider;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            _provider = TenantHost.Register(services => {
                services.AddLogging();
                scenarios.AddTenantStores(services, database);
                scenarios.AddTo(services);
                services.AddElarionQueues(configure: static options => options.RunWorker = false);
            }).BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }
}

/// <summary>What a send tells the workers, without a database.</summary>
public sealed class OutsideConsumerWakeUpTests {
    [Fact]
    public async Task Spec0142_FR008_AMessageForAConsumerOutside_WakesNoWorker() {
        var sent = new SentHints();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISqlHints>(sent);
        QueueFixture.Add(services);
        await using var provider = services.BuildServiceProvider();
        var hints = provider.GetRequiredService<QueueHints>();

        hints.Committed("", "tests.labels", null);
        hints.Committed("", "tests.expiring", null);

        Assert.Equal([$"{QueueHints.Channel}:/tests.expiring"], sent.All);
    }

    private sealed class SentHints : ISqlHints {
        public List<string> All { get; } = [];

        public void Send(string channel, string name) {
            All.Add(channel + ":" + name);
        }

        public IAsyncDisposable Listen(string channel, ISqlHintListener listener) {
            throw new NotSupportedException();
        }
    }
}
