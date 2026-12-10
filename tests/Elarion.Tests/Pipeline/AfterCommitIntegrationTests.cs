using System.Data;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// After-commit work and the declared isolation level over a real PostgreSQL transaction (ADR-0123): the work sees
/// the handler's writes as committed from another connection, and finds the change tracker flushed.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AfterCommitIntegrationTests(PostgreSqlUnitOfWorkFixture fixture)
    : IClassFixture<PostgreSqlUnitOfWorkFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheWorkRuns_WhenTheWritesAreVisibleToAnotherConnection_AndTheTrackerIsFlushed() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var id = Guid.CreateVersion7().ToString("N");
        await using var session = fixture.CreateSession();
        var context = session.Context;
        var work = new AfterCommitWork();
        int? committedRows = null;
        EntityState? trackedState = null;
        var handler = Pipeline(session.UnitOfWork, work, new InsertWidget(context, work, (row, ct) => {
            trackedState = context.Entry(row).State;
            return CountAsync(id, ct).ContinueWith(count => committedRows = count.Result, ct);
        }));

        var result = await handler.HandleAsync(new Insert(id), Ct);

        result.IsSuccess.Should().BeTrue();
        committedRows.Should().Be(1);
        trackedState.Should().Be(EntityState.Unchanged);
    }

    [Fact]
    public async Task FailedResult_CommitsNothing_AndRunsNoWork() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var id = Guid.CreateVersion7().ToString("N");
        await using var session = fixture.CreateSession();
        var context = session.Context;
        var work = new AfterCommitWork();
        var ran = false;
        var handler = Pipeline(session.UnitOfWork, work, new InsertWidget(context, work, (_, _) => {
            ran = true;
            return Task.CompletedTask;
        }) { Fail = true });

        var result = await handler.HandleAsync(new Insert(id), Ct);

        result.IsSuccess.Should().BeFalse();
        ran.Should().BeFalse();
        (await CountAsync(id, Ct)).Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHandlerSentFromTheWork_RunsInATransactionOfItsOwn_OnTheSameDbContext(bool followUpFails) {
        // The documented way to give after-commit work a transaction: dispatch a handler. The request's transaction
        // has committed, so the follow-up opens a new one; its failure rolls back only its own writes.
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var id = Guid.CreateVersion7().ToString("N");
        var followUpId = Guid.CreateVersion7().ToString("N");
        await using var session = fixture.CreateSession();
        var context = session.Context;
        var work = new AfterCommitWork();
        var followUp = new InsertFollowUp(context) { Fail = followUpFails };
        var followUpPipeline = Pipeline(session.UnitOfWork, work, followUp);
        Result<string>? followUpResult = null;
        var handler = Pipeline(session.UnitOfWork, work, new InsertWidget(context, work, async (_, ct) =>
            followUpResult = await followUpPipeline.HandleAsync(new Insert(followUpId), ct)));

        var result = await handler.HandleAsync(new Insert(id), Ct);

        result.IsSuccess.Should().BeTrue();
        followUpResult!.Value.IsSuccess.Should().Be(!followUpFails);
        followUp.SawTransaction.Should().BeTrue();
        (await CountAsync(id, Ct)).Should().Be(1);
        (await CountAsync(followUpId, Ct)).Should().Be(followUpFails ? 0 : 1);
    }

    [Fact]
    public async Task ADeclaredIsolationLevel_OpensTheUnitOfWorkAtThatLevel() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var result = await ReadSettingAsync(
            "transaction_isolation", new TransactionDeclaration(IsolationLevel: IsolationLevel.Serializable), null);

        result.Should().Be("serializable");
    }

    [Fact]
    public async Task WithoutADeclaration_TheProviderLevelAndTheDefaultLockTimeoutApply() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        (await ReadSettingAsync("transaction_isolation", default, null)).Should().Be("read committed");
        (await ReadSettingAsync("lock_timeout", default, null)).Should().Be("5s");
    }

    [Theory]
    [InlineData(200, "200ms")]
    [InlineData(0, "0")]
    public async Task ADeclaredLockTimeout_WinsOverTheHosts(int milliseconds, string expected) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var result = await ReadSettingAsync(
            "lock_timeout", new TransactionDeclaration(LockTimeout: TimeSpan.FromMilliseconds(milliseconds)),
            new TransactionOptions { LockTimeout = TimeSpan.FromSeconds(30) });

        result.Should().Be(expected);
    }

    [Fact]
    public async Task AHostWithoutALockTimeout_LeavesTheDatabasesSetting() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var result = await ReadSettingAsync("lock_timeout", default, new TransactionOptions { LockTimeout = null });

        result.Should().Be("0");
    }

    private async Task<string> ReadSettingAsync(
        string setting, TransactionDeclaration declaration, TransactionOptions? options) {
        await using var session = fixture.CreateSession();
        var decorator = new TransactionDecorator<ReadIsolation, Result<string>>(
            new ReadSettingHandler(session.Context, setting), session.UnitOfWork, [], [],
            declaration: declaration, options: options);

        return (await decorator.HandleAsync(new ReadIsolation(), Ct)).Value;
    }

    [Fact]
    public async Task NestedScope_AskingForAnotherLevel_Throws_InsteadOfRunningWeaker() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var session = fixture.CreateSession();
        var context = session.Context;
        var unitOfWork = session.UnitOfWork;
        await using var outer = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);

        var act = async () => await unitOfWork.BeginAsync(
            new UnitOfWorkOptions { IsolationLevel = IsolationLevel.Serializable }, Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Serializable*");
    }

    private async Task<int> CountAsync(string id, CancellationToken ct) {
        await using var other = fixture.CreateContext();
        return await other.Widgets.CountAsync(row => row.Id == id, ct);
    }

    private static IHandler<Insert, Result<string>> Pipeline(IUnitOfWork unitOfWork, AfterCommitWork work,
        IHandler<Insert, Result<string>> inner) {
        return new AfterCommitDecorator<Insert, Result<string>>(
            new TransactionDecorator<Insert, Result<string>>(inner, unitOfWork, [], []),
            work,
            new HandlerMetadata(typeof(InsertWidget), typeof(Insert), typeof(Result<string>)));
    }

    private sealed record Insert(string Id) : ICommand;

    // Adds the row without saving: the commit's flush writes it, so the test also covers "commit flushes".
    private sealed class InsertWidget(UnitOfWorkDbContext context, IAfterCommit afterCommit,
        Func<WidgetRow, CancellationToken, Task> work) : IHandler<Insert, Result<string>> {
        public bool Fail { get; init; }

        public ValueTask<Result<string>> HandleAsync(Insert request, CancellationToken ct) {
            var row = new WidgetRow { Id = request.Id, Name = "after-commit" };
            context.Widgets.Add(row);
            afterCommit.Enqueue(async stopping => await work(row, stopping));
            return ValueTask.FromResult(Fail
                ? Result<string>.Failure(AppError.BusinessRule("no"))
                : Result<string>.Success(request.Id));
        }
    }

    private sealed class InsertFollowUp(UnitOfWorkDbContext context) : IHandler<Insert, Result<string>> {
        public bool Fail { get; init; }
        public bool SawTransaction { get; private set; }

        public async ValueTask<Result<string>> HandleAsync(Insert request, CancellationToken ct) {
            SawTransaction = context.Database.CurrentTransaction is not null;
            context.Widgets.Add(new WidgetRow { Id = request.Id, Name = "follow-up" });
            await context.SaveChangesAsync(ct);
            return Fail ? Result<string>.Failure(AppError.BusinessRule("no")) : Result<string>.Success(request.Id);
        }
    }

    private sealed record ReadIsolation : ICommand;

    private sealed class ReadSettingHandler(UnitOfWorkDbContext context, string setting)
        : IHandler<ReadIsolation, Result<string>> {
        public async ValueTask<Result<string>> HandleAsync(ReadIsolation request, CancellationToken ct) {
            return await context.Database
                .SqlQueryRaw<string>("SELECT current_setting({0}) AS \"Value\"", setting)
                .SingleAsync(ct);
        }
    }
}
