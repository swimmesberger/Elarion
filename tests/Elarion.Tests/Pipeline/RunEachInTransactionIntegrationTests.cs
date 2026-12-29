using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// <see cref="UnitOfWorkEachInTransactionExtensions.RunEachInTransactionAsync{TItem}"/> for a job that writes through a
/// context on the SQL session, against real PostgreSQL: every item commits or rolls back on its own, a failing item is
/// logged and neither stops the run nor leaks its tracked entities into the next item's save, and no item works on what
/// the context tracked before the list (spec 0152, FR-005).
/// </summary>
[Trait("Category", "Integration")]
public sealed class RunEachInTransactionIntegrationTests(PostgreSqlUnitOfWorkFixture fixture)
    : IClassFixture<PostgreSqlUnitOfWorkFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewId() {
        return Guid.CreateVersion7().ToString("N");
    }

    [Fact]
    public async Task EachItem_CommitsOnItsOwn_AndAFailureOrSkipRollsBackOnlyThatItem() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        string[] ids = [NewId(), NewId(), NewId(), NewId()];
        var logger = new ErrorRecordingLogger();

        await using var session = fixture.CreateSession();
        var context = session.Context;
        var result = await session.UnitOfWork.RunEachInTransactionAsync(ids, async (id, ct) => {
            context.Widgets.Add(new WidgetRow { Id = id, Name = "item" });
            if (id == ids[1]) {
                // Written inside the item's transaction, then the item fails: both must roll back.
                await context.SaveChangesAsync(ct);
                throw new InvalidOperationException("boom");
            }

            return id != ids[2];
        }, logger, Ct);

        result.Should().Be(new EachInTransactionResult { Committed = 2, Skipped = 1, Failed = 1 });
        result.Total.Should().Be(4);
        context.ChangeTracker.Entries().Should().BeEmpty();
        context.Database.CurrentTransaction.Should().BeNull();
        logger.Errors.Should().ContainSingle()
            .Which.Should().Match<(string Message, Exception? Exception)>(e =>
                e.Message.Contains(ids[1]) && e.Exception is InvalidOperationException);

        await using var verify = fixture.CreateContext();
        var stored = await verify.Widgets.Where(w => ids.Contains(w.Id)).Select(w => w.Id).ToListAsync(Ct);
        stored.Should().BeEquivalentTo([ids[0], ids[3]]);
    }

    [Fact]
    public async Task FailedItem_LeavesNothingTrackedForTheNextItemToSave() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var leaked = NewId();
        var next = NewId();

        await using var session = fixture.CreateSession();
        var context = session.Context;
        var result = await session.UnitOfWork.RunEachInTransactionAsync([leaked, next], (id, _) => {
            if (id == leaked) {
                // Added but never saved: without the clear, the next item's commit would insert it.
                context.Widgets.Add(new WidgetRow { Id = leaked, Name = "leaked" });
                throw new InvalidOperationException("boom");
            }

            context.Widgets.Add(new WidgetRow { Id = next, Name = "next" });
            return ValueTask.FromResult(true);
        }, new ErrorRecordingLogger(), Ct);

        result.Should().Be(new EachInTransactionResult { Committed = 1, Skipped = 0, Failed = 1 });
        await using var verify = fixture.CreateContext();
        (await verify.Widgets.CountAsync(w => w.Id == leaked, Ct)).Should().Be(0);
        (await verify.Widgets.CountAsync(w => w.Id == next, Ct)).Should().Be(1);
    }

    [Fact]
    public async Task FailingCommit_CountsAsFailed_AndTheRunContinues() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var id = NewId();
        var after = NewId();
        var logger = new ErrorRecordingLogger();

        await using var session = fixture.CreateSession();
        var context = session.Context;
        // The same primary key twice: the second item's save violates the key.
        var result = await session.UnitOfWork.RunEachInTransactionAsync([id, id, after], (item, _) => {
            context.Widgets.Add(new WidgetRow { Id = item, Name = "dup" });
            return ValueTask.FromResult(true);
        }, logger, Ct);

        result.Should().Be(new EachInTransactionResult { Committed = 2, Skipped = 0, Failed = 1 });
        logger.Errors.Should().ContainSingle().Which.Exception.Should().BeOfType<DbUpdateException>();
        await using var verify = fixture.CreateContext();
        (await verify.Widgets.CountAsync(w => w.Id == id || w.Id == after, Ct)).Should().Be(2);
    }

    [Fact]
    public async Task Cancellation_RollsTheCurrentItemBack_AndIsRethrownNotLogged() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var first = NewId();
        var second = NewId();
        var logger = new ErrorRecordingLogger();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await using var session = fixture.CreateSession();
        var context = session.Context;
        var run = () => session.UnitOfWork.RunEachInTransactionAsync([first, second], async (id, ct) => {
            context.Widgets.Add(new WidgetRow { Id = id, Name = "item" });
            if (id == second) {
                await context.SaveChangesAsync(ct);
                await cts.CancelAsync();
                ct.ThrowIfCancellationRequested();
            }

            return true;
        }, logger, cts.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        logger.Errors.Should().BeEmpty();
        context.ChangeTracker.Entries().Should().BeEmpty();
        await using var verify = fixture.CreateContext();
        (await verify.Widgets.CountAsync(w => w.Id == first, Ct)).Should().Be(1);
        (await verify.Widgets.CountAsync(w => w.Id == second, Ct)).Should().Be(0);
    }

    [Fact]
    public async Task OpenTransaction_IsRefused() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        await using var session = fixture.CreateSession();
        var context = session.Context;
        await using var transaction = await session.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        var run = () => session.UnitOfWork.RunEachInTransactionAsync(
            [NewId()], (_, _) => ValueTask.FromResult(true), new ErrorRecordingLogger(), Ct);

        (await run.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*already has one*");
    }

    [Fact]
    public async Task Spec0152_FR005_UnsavedChanges_AreRefusedByName_AndNothingIsSaved() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var pending = NewId();
        var reached = 0;

        await using (var session = fixture.CreateSession()) {
            var context = session.Context;
            context.Widgets.Add(new WidgetRow { Id = pending, Name = "pending" });
            var run = () => session.UnitOfWork.RunEachInTransactionAsync([NewId()], (_, _) => {
                reached++;
                return ValueTask.FromResult(true);
            }, new ErrorRecordingLogger(), Ct);

            (await run.Should().ThrowAsync<InvalidOperationException>())
                .WithMessage($"*{nameof(UnitOfWorkDbContext)} has unsaved changes*");
            context.ChangeTracker.HasChanges().Should().BeTrue("the caller's changes are left as they were");
        }

        reached.Should().Be(0);
        await using var verify = fixture.CreateContext();
        (await verify.Widgets.CountAsync(w => w.Id == pending, Ct)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0152_FR005_TheFirstItem_WorksOnTheRowAsItIsNow_NotAsTheListReadIt() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var id = NewId();
        await using (var seed = fixture.CreateContext()) {
            seed.VersionedWidgets.Add(new VersionedWidgetRow { Id = id, Name = "as listed", Version = 1 });
            await seed.SaveChangesAsync(Ct);
        }

        await using var session = fixture.CreateSession();
        var context = session.Context;
        var listed = await context.VersionedWidgets.Where(w => w.Id == id).ToListAsync(Ct);
        await using (var other = fixture.CreateContext())
            await other.VersionedWidgets.Where(w => w.Id == id)
                .ExecuteUpdateAsync(set => set.SetProperty(w => w.Name, "changed meanwhile"), Ct);

        List<string> seen = [];
        await session.UnitOfWork.RunEachInTransactionAsync(listed, async (item, ct) => {
            seen.Add((await context.VersionedWidgets.SingleAsync(w => w.Id == item.Id, ct)).Name);
            return true;
        }, new ErrorRecordingLogger(), Ct);

        seen.Should().Equal("changed meanwhile");
    }
}
