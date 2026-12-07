using System.Data;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Pipeline;
using Elarion.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// The acceptance scenarios of spec 0011 and spec 0020 against PostgreSQL: a command that loses to a concurrent one
/// answers its caller with a conflict and the kind's code, and nothing it wrote is stored; a transaction the database
/// aborted runs again first. Each failure is produced for real, with a second transaction held at the point where it
/// makes the command lose.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ConcurrencyFailureAcceptanceTests(PostgreSqlUnitOfWorkFixture fixture)
    : IClassFixture<PostgreSqlUnitOfWorkFixture> {
    private const string CreateTables =
        "CREATE TABLE IF NOT EXISTS concurrency_rows (id text PRIMARY KEY, owner text NOT NULL); " +
        "CREATE TABLE IF NOT EXISTS concurrency_items (grp text NOT NULL, n int NOT NULL)";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AStaleRowOnTheEfTier_IsAConflict_AndNothingTheCommandWroteIsStored() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var id = NewId();
        await using (var seed = fixture.CreateContext()) {
            seed.VersionedWidgets.Add(new VersionedWidgetRow { Id = id, Name = "original", Version = 1 });
            await seed.SaveChangesAsync(Ct);
        }

        await using var session = fixture.CreateSession();
        var context = session.Context;
        var result = await Decorate(session, new Handler<UnitOfWorkDbContext>(context, async (db, ct) => {
            db.Widgets.Add(new WidgetRow { Id = id, Name = "side effect" });
            await db.SaveChangesAsync(ct);
            var row = await db.VersionedWidgets.SingleAsync(r => r.Id == id, ct);
            await ChangeElsewhereAsync(id, "theirs", ct);
            row.Name = "mine";
            row.Version++;
            await db.SaveChangesAsync(ct);
        })).HandleAsync(new Command(), Ct);

        result.Error.Kind.Should().Be(ErrorKind.Conflict);
        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyConflict);
        await using var verify = fixture.CreateContext();
        (await verify.Widgets.AnyAsync(w => w.Id == id, Ct)).Should().BeFalse();
        (await verify.VersionedWidgets.SingleAsync(r => r.Id == id, Ct)).Name.Should().Be("theirs");
    }

    [Fact]
    public async Task ASerializationFailureInEveryRun_RunsThreeTimes_ThenIsContended_AndNotAStaleRow() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var id = NewId();
        await using (var seed = fixture.CreateContext()) {
            seed.VersionedWidgets.Add(new VersionedWidgetRow { Id = id, Name = "original", Version = 1 });
            await seed.SaveChangesAsync(Ct);
        }

        // At Serializable the snapshot is taken by the first read; a row another command changed after it cannot be
        // updated ("could not serialize access due to concurrent update"), and EF reports it from SaveChanges.
        await using var session = fixture.CreateSession();
        var context = session.Context;
        var runs = 0;
        var result = await Decorate(session, new Handler<UnitOfWorkDbContext>(context, async (db, ct) => {
            runs++;
            var row = await db.VersionedWidgets.SingleAsync(r => r.Id == id, ct);
            await ChangeElsewhereAsync(id, "theirs", ct);
            row.Name = "mine";
            await db.SaveChangesAsync(ct);
        }), Serializable).HandleAsync(new Command(), Ct);

        result.Error.Kind.Should().Be(ErrorKind.Conflict);
        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyContended);
        runs.Should().Be(3);
    }

    [Fact]
    public async Task ASerializationFailure_RunsAgain_AndStoresOnlyWhatTheCommittedRunWrote() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var (id, sideEffect) = (NewId(), NewId());
        await using (var seed = fixture.CreateContext()) {
            seed.VersionedWidgets.Add(new VersionedWidgetRow { Id = id, Name = "original", Version = 1 });
            await seed.SaveChangesAsync(Ct);
        }

        // The first run tracks a row it never saves and loses; the second wins. Without the reset, the commit of the
        // second run would flush the first run's row too.
        await using var session = fixture.CreateSession();
        var context = session.Context;
        var runs = 0;
        var result = await Decorate(session, new Handler<UnitOfWorkDbContext>(context, async (db, ct) => {
            // The read takes the snapshot.
            _ = await db.VersionedWidgets.AsNoTracking().SingleAsync(r => r.Id == id, ct);
            if (++runs == 1) {
                db.Widgets.Add(new WidgetRow { Id = sideEffect, Name = "first run" });
                await ChangeElsewhereAsync(id, "theirs", ct);
            }

            await db.VersionedWidgets.Where(r => r.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Name, "mine"), ct);
        }), Serializable).HandleAsync(new Command(), Ct);

        result.IsSuccess.Should().BeTrue();
        runs.Should().Be(2);
        await using var verify = fixture.CreateContext();
        (await verify.VersionedWidgets.SingleAsync(r => r.Id == id, Ct)).Name.Should().Be("mine");
        (await verify.Widgets.AnyAsync(w => w.Id == sideEffect, Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task ASerializationFailureAtTheCommit_IsContended_AndNothingTheCommandWroteIsStored() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var group = NewId();
        await using var setup = fixture.CreateContext();
        await setup.Database.ExecuteSqlRawAsync(CreateTables, Ct);

        // Write skew: both transactions count the group and add a row; the other one commits first, so this command's
        // commit is the one PostgreSQL refuses.
        await using var other = fixture.CreateContext();
        await using var otherTransaction = await other.Database.BeginTransactionAsync(IsolationLevel.Serializable, Ct);
        await CountAsync(other, group, Ct);

        await using var session = fixture.CreateSession();
        var context = session.Context;
        var result = await Decorate(session, new Handler<UnitOfWorkDbContext>(context, async (db, ct) => {
            await CountAsync(db, group, ct);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO concurrency_items (grp, n) VALUES ({0}, 1)", [group], ct);
            await other.Database.ExecuteSqlRawAsync(
                "INSERT INTO concurrency_items (grp, n) VALUES ({0}, 2)", [group], ct);
            await otherTransaction.CommitAsync(ct);
        }), SerializableOnce).HandleAsync(new Command(), Ct);

        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyContended);
        await using var verify = fixture.CreateContext();
        (await verify.Database.SqlQueryRaw<int>(
                "SELECT n AS \"Value\" FROM concurrency_items WHERE grp = {0}", group).ToListAsync(Ct))
            .Should().Equal(2);
    }

    [Fact]
    public async Task TwoCommandsThatDeadlock_BothSucceed_TheVictimRunningAgain() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var (first, second) = (NewId(), NewId());
        await using (var setup = fixture.CreateContext()) {
            await setup.Database.ExecuteSqlRawAsync(CreateTables, Ct);
            await setup.Database.ExecuteSqlRawAsync(
                "INSERT INTO concurrency_rows (id, owner) VALUES ({0}, 'nobody'), ({1}, 'nobody')", [first, second], Ct);
        }

        var aLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sessionA = fixture.CreateSession();
        await using var sessionB = fixture.CreateSession();
        var (runsA, runsB) = (new StrongBox<int>(), new StrongBox<int>());
        var commandA = Decorate(sessionA, LockInOrder(sessionA.Context, "a", first, second, aLocked, bLocked.Task, runsA));
        var commandB = Decorate(sessionB, LockInOrder(sessionB.Context, "b", second, first, bLocked, aLocked.Task, runsB));

        var results = await Task.WhenAll(
            commandA.HandleAsync(new Command(), Ct).AsTask(), commandB.HandleAsync(new Command(), Ct).AsTask());

        results.Should().AllSatisfy(r => r.IsSuccess.Should().BeTrue());
        (runsA.Value + runsB.Value).Should().Be(3);
        var victim = runsA.Value == 2 ? "a" : "b";
        await using var verify = fixture.CreateContext();
        (await verify.Database.SqlQueryRaw<string>(
                "SELECT owner AS \"Value\" FROM concurrency_rows WHERE id IN ({0}, {1})", first, second).ToListAsync(Ct))
            .Should().AllBe(victim);
    }

    [Fact]
    public async Task TheVictimOfADeadlock_WithoutRetries_IsContended_AndTheOtherCommandCompletes() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var (first, second) = (NewId(), NewId());
        await using (var setup = fixture.CreateContext()) {
            await setup.Database.ExecuteSqlRawAsync(CreateTables, Ct);
            await setup.Database.ExecuteSqlRawAsync(
                "INSERT INTO concurrency_rows (id, owner) VALUES ({0}, 'nobody'), ({1}, 'nobody')", [first, second], Ct);
        }

        // Each command locks its first row, waits until the other holds its own, then asks for the other's row.
        var aLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sessionA = fixture.CreateSession();
        await using var sessionB = fixture.CreateSession();
        var (contextA, contextB) = (sessionA.Context, sessionB.Context);
        var commandA = Decorate(sessionA, LockInOrder(contextA, "a", first, second, aLocked, bLocked.Task), Once);
        var commandB = Decorate(sessionB, LockInOrder(contextB, "b", second, first, bLocked, aLocked.Task), Once);

        var results = await Task.WhenAll(
            commandA.HandleAsync(new Command(), Ct).AsTask(), commandB.HandleAsync(new Command(), Ct).AsTask());

        results.Should().ContainSingle(r => r.IsSuccess);
        var victim = results.Single(r => !r.IsSuccess);
        victim.Error.Code.Should().Be(ErrorCodes.ConcurrencyContended);
        var winner = results[0].IsSuccess ? "a" : "b";
        await using var verify = fixture.CreateContext();
        (await verify.Database.SqlQueryRaw<string>(
                "SELECT owner AS \"Value\" FROM concurrency_rows WHERE id IN ({0}, {1})", first, second).ToListAsync(Ct))
            .Should().AllBe(winner);
    }

    [Fact]
    public async Task ALockThatIsNotAvailableInTime_IsLocked() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var id = NewId();
        await using (var setup = fixture.CreateContext()) {
            await setup.Database.ExecuteSqlRawAsync(CreateTables, Ct);
            await setup.Database.ExecuteSqlRawAsync(
                "INSERT INTO concurrency_rows (id, owner) VALUES ({0}, 'nobody')", [id], Ct);
        }

        await using var holder = fixture.CreateContext();
        await using var held = await holder.Database.BeginTransactionAsync(Ct);
        await holder.Database.ExecuteSqlRawAsync("SELECT 1 FROM concurrency_rows WHERE id = {0} FOR UPDATE", [id], Ct);

        await using var session = fixture.CreateSession();
        var context = session.Context;
        var result = await Decorate(session, new Handler<UnitOfWorkDbContext>(context, async (db, ct) => {
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = 50", ct);
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE concurrency_rows SET owner = 'command' WHERE id = {0}", [id], ct);
        })).HandleAsync(new Command(), Ct);

        result.Error.Kind.Should().Be(ErrorKind.Conflict);
        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyLocked);
        await held.RollbackAsync(Ct);
    }

    [Fact]
    public async Task AnApplicationsTranslator_AnswersALockThatIsNotAvailableItsOwnWay() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var id = NewId();
        await using (var setup = fixture.CreateContext()) {
            await setup.Database.ExecuteSqlRawAsync(CreateTables, Ct);
            await setup.Database.ExecuteSqlRawAsync(
                "INSERT INTO concurrency_rows (id, owner) VALUES ({0}, 'nobody')", [id], Ct);
        }

        await using var holder = fixture.CreateContext();
        await using var held = await holder.Database.BeginTransactionAsync(Ct);
        await holder.Database.ExecuteSqlRawAsync("SELECT 1 FROM concurrency_rows WHERE id = {0} FOR UPDATE", [id], Ct);

        await using var session = fixture.CreateSession();
        var context = session.Context;
        var decorator = new TransactionDecorator<Command, Result<string>>(
            new Handler<UnitOfWorkDbContext>(context, async (db, ct) =>
                await db.Database.ExecuteSqlRawAsync(
                    "SELECT 1 FROM concurrency_rows WHERE id = {0} FOR UPDATE NOWAIT", [id], ct)),
            session.UnitOfWork,
            [new KindTranslator(ConcurrencyFailureKind.LockNotAvailable, AppError.Conflict("In use.", "rows.in_use"))],
            [new StaleRowConcurrencyFailureClassifier()]);

        var result = await decorator.HandleAsync(new Command(), Ct);

        result.Error.Code.Should().Be("rows.in_use");
        await held.RollbackAsync(Ct);
    }

    private static readonly TransactionDeclaration Serializable = new(IsolationLevel.Serializable);

    private static readonly TransactionDeclaration SerializableOnce = new(IsolationLevel.Serializable, Retries: 0);

    private static readonly TransactionDeclaration Once = new(Retries: 0);

    private static TransactionDecorator<Command, Result<string>> Decorate(
        SessionScope<UnitOfWorkDbContext> session, IHandler<Command, Result<string>> handler,
        TransactionDeclaration declaration = default) {
        // The classifiers an application on EF Core gets from AddElarionDbContext; core reads the SQLSTATE itself.
        return new TransactionDecorator<Command, Result<string>>(
            handler, session.UnitOfWork, [],
            [.. session.Services.GetServices<IConcurrencyFailureClassifier>()], declaration: declaration);
    }

    private static Handler<UnitOfWorkDbContext> LockInOrder(
        UnitOfWorkDbContext context, string owner, string firstId, string secondId,
        TaskCompletionSource locked, Task otherLocked, StrongBox<int>? runs = null) {
        return new Handler<UnitOfWorkDbContext>(context, async (db, ct) => {
            if (runs is not null) runs.Value++;
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE concurrency_rows SET owner = {0} WHERE id = {1}", [owner, firstId], ct);
            locked.TrySetResult();
            await otherLocked.WaitAsync(ct);
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE concurrency_rows SET owner = {0} WHERE id = {1}", [owner, secondId], ct);
        });
    }

    private async Task ChangeElsewhereAsync(string id, string name, CancellationToken ct) {
        await using var other = fixture.CreateContext();
        var row = await other.VersionedWidgets.SingleAsync(r => r.Id == id, ct);
        row.Name = name;
        row.Version++;
        await other.SaveChangesAsync(ct);
    }

    private static Task<int> CountAsync(UnitOfWorkDbContext context, string group, CancellationToken ct) {
        return context.Database.SqlQueryRaw<int>(
            "SELECT count(*)::int AS \"Value\" FROM concurrency_items WHERE grp = {0}", group).SingleAsync(ct);
    }

    private static string NewId() {
        return Guid.CreateVersion7().ToString("N");
    }

    private sealed record Command : ICommand;

    private sealed class Handler<TContext>(TContext context, Func<TContext, CancellationToken, Task> work)
        : IHandler<Command, Result<string>> {
        public async ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
            await work(context, ct);
            return Result<string>.Success("done");
        }
    }

    private sealed class KindTranslator(ConcurrencyFailureKind kind, AppError error) : IUnitOfWorkFailureTranslator {
        public AppError? Translate(UnitOfWorkFailureContext context) =>
            context.ConcurrencyFailure == kind ? error : null;
    }
}
