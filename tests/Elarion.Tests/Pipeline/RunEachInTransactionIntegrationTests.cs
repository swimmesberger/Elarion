using AwesomeAssertions;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// Integration tests for <see cref="DbContextEachInTransactionExtensions.RunEachInTransactionAsync{TItem}"/> against
/// real PostgreSQL: every item commits or rolls back on its own, a failing item is logged and neither stops the run
/// nor leaks its tracked entities into the next item's save.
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
        var logger = new RecordingLogger();

        await using var context = fixture.CreateContext();
        var result = await context.RunEachInTransactionAsync(ids, async (id, ct) => {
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

        await using var context = fixture.CreateContext();
        var result = await context.RunEachInTransactionAsync([leaked, next], (id, _) => {
            if (id == leaked) {
                // Added but never saved: without the clear, the next item's commit would insert it.
                context.Widgets.Add(new WidgetRow { Id = leaked, Name = "leaked" });
                throw new InvalidOperationException("boom");
            }

            context.Widgets.Add(new WidgetRow { Id = next, Name = "next" });
            return ValueTask.FromResult(true);
        }, new RecordingLogger(), Ct);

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
        var logger = new RecordingLogger();

        await using var context = fixture.CreateContext();
        // The same primary key twice: the second item's save violates the key.
        var result = await context.RunEachInTransactionAsync([id, id, after], (item, _) => {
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
        var logger = new RecordingLogger();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await using var context = fixture.CreateContext();
        var run = () => context.RunEachInTransactionAsync([first, second], async (id, ct) => {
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

        await using var context = fixture.CreateContext();
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        var run = () => context.RunEachInTransactionAsync(
            [NewId()], (_, _) => ValueTask.FromResult(true), new RecordingLogger(), Ct);

        (await run.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*already has one*");
    }

    [Fact]
    public async Task UnsavedChanges_AreRefused() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        await using var context = fixture.CreateContext();
        context.Widgets.Add(new WidgetRow { Id = NewId(), Name = "pending" });
        var run = () => context.RunEachInTransactionAsync(
            [NewId()], (_, _) => ValueTask.FromResult(true), new RecordingLogger(), Ct);

        (await run.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*unsaved changes*");
    }

    private sealed class RecordingLogger : ILogger {
        public List<(string Message, Exception? Exception)> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) {
            if (logLevel == LogLevel.Error)
                Errors.Add((formatter(state, exception), exception));
        }
    }
}
