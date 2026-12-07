using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The acceptance scenarios of spec 0028 (archive tables on the SQL tier), run against every supported database by a
/// derived class: one test per scenario, named after it. The scenario that needs PostgreSQL's <c>xmin</c> lives in the
/// PostgreSQL class.
/// </summary>
public abstract class SqlArchiveTablesTests {
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract bool IsAvailable { get; }

    protected abstract string SkipReason { get; }

    /// <summary>A scoped session over the database, as a handler gets one.</summary>
    private protected abstract SqlSession NewSession();

    protected void SkipUnlessAvailable() {
        Assert.SkipUnless(IsAvailable, SkipReason);
    }

    protected static DateTimeOffset Now() {
        var now = DateTimeOffset.UtcNow;
        return new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
    }

    private static SqlArchiveStamp Stamp(string? by = "ada") {
        return new SqlArchiveStamp(Now(), by);
    }

    private async Task<ArchiveOrder> StoreOrderAsync(string customer = "Ada", int version = 0) {
        await using var session = NewSession();
        return await session.InsertAsync(
            new ArchiveOrder { Id = Guid.CreateVersion7(), Customer = customer, Status = KeyOrderStatus.Open, Version = version },
            Ct);
    }

    private async Task<ArchiveOrder?> LoadOrderAsync(Guid id) {
        await using var session = NewSession();
        return await session.FindAsync(ArchiveOrder.ByKey(id), Ct);
    }

    private async Task<IReadOnlyList<ArchiveOrderArchived>> LoadArchivedAsync(Guid id) {
        await using var session = NewSession();
        return await session.FindArchivedAsync(ArchiveOrder.ByKey(id), Ct);
    }

    // ---- Archive a row -------------------------------------------------------------------------------

    [Fact]
    public async Task ArchiveByKey_StoredRow_MovesItWithTheStamp_AndAnswersTrue() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync();
        var stamp = Stamp();

        await using var session = NewSession();
        var archived = await session.ArchiveAsync(ArchiveOrder.ByKey(order.Id), stamp, Ct);

        archived.Should().BeTrue();
        (await LoadOrderAsync(order.Id)).Should().BeNull();
        (await LoadArchivedAsync(order.Id)).Should().Equal(new ArchiveOrderArchived(order, stamp.ArchivedAt, "ada"));
    }

    [Fact]
    public async Task ArchiveByKey_NoRowWithTheKey_AnswersFalse_AndArchivesNothing() {
        SkipUnlessAvailable();
        var id = Guid.CreateVersion7();

        await using var session = NewSession();
        var archived = await session.ArchiveAsync(ArchiveOrder.ByKey(id), Stamp(), Ct);

        archived.Should().BeFalse();
        (await LoadArchivedAsync(id)).Should().BeEmpty();
    }

    [Fact]
    public async Task ArchiveByKey_WithoutACaller_StoresNoCaller() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync();

        await using var session = NewSession();
        await session.ArchiveAsync(ArchiveOrder.ByKey(order.Id), Stamp(by: null), Ct);

        (await LoadArchivedAsync(order.Id)).Should().ContainSingle().Which.ArchivedBy.Should().BeNull();
    }

    [Fact]
    public async Task ArchiveByKey_InARolledBackTransaction_LeavesTheRowLive() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync();

        await using (var session = NewSession()) {
            IUnitOfWork unitOfWork = session;
            await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await session.ArchiveAsync(ArchiveOrder.ByKey(order.Id), Stamp(), Ct)).Should().BeTrue();
            // Inside the transaction the move is visible.
            (await session.FindAsync(ArchiveOrder.ByKey(order.Id), Ct)).Should().BeNull();
            (await session.FindArchivedAsync(ArchiveOrder.ByKey(order.Id), Ct)).Should().ContainSingle();
            await scope.RollbackAsync(Ct);
        }

        (await LoadOrderAsync(order.Id)).Should().Be(order);
        (await LoadArchivedAsync(order.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task ArchiveByKey_InACommittedTransaction_MovesTheRow() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync();

        await using (var session = NewSession()) {
            IUnitOfWork unitOfWork = session;
            await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await session.ArchiveAsync(ArchiveOrder.ByKey(order.Id), Stamp(), Ct);
            await scope.CommitAsync(Ct);
        }

        (await LoadOrderAsync(order.Id)).Should().BeNull();
        (await LoadArchivedAsync(order.Id)).Should().ContainSingle();
    }

    [Fact]
    public async Task ArchiveByKey_ARowAForeignKeyStillReferences_Fails_AndMovesNothing() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync();
        await using (var setup = NewSession())
            await setup.ExecuteAsync($"INSERT INTO archive_order_notes (order_id, text) VALUES ({order.Id}, {"note"})", Ct);

        await using var session = NewSession();
        var archive = async () => await session.ArchiveAsync(ArchiveOrder.ByKey(order.Id), Stamp(), Ct);

        await archive.Should().ThrowAsync<DbException>();
        (await LoadOrderAsync(order.Id)).Should().Be(order);
        (await LoadArchivedAsync(order.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task QueryOfTheLiveTable_WithoutAPredicate_DoesNotReturnArchivedRows() {
        SkipUnlessAvailable();
        var customer = "Q" + Guid.CreateVersion7().ToString("N");
        var kept = await StoreOrderAsync(customer);
        var archived = await StoreOrderAsync(customer);
        await using var session = NewSession();
        await session.ArchiveAsync(ArchiveOrder.ByKey(archived.Id), Stamp(), Ct);

        var live = await session.QueryAsync<ArchiveOrder>($"{ArchiveOrder.Select} WHERE customer = {customer}", Ct);
        var inArchive = await session.QueryAsync<ArchiveOrderArchived>(
            $"{ArchiveOrderArchived.Select} WHERE customer = {customer}", Ct);

        live.Should().Equal(kept);
        inArchive.Select(row => row.ArchiveOrder).Should().Equal(archived);
    }

    // ---- Archive a row a person saw at a version ----------------------------------------------------

    [Fact]
    public async Task ArchiveRow_AtTheStoredVersion_MovesIt() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(version: 3);

        await using var session = NewSession();
        var result = await session.ArchiveAsync(order, Stamp(), Ct);

        result.IsSuccess.Should().BeTrue();
        (await LoadOrderAsync(order.Id)).Should().BeNull();
        (await LoadArchivedAsync(order.Id)).Should().ContainSingle().Which.ArchiveOrder.Should().Be(order);
    }

    [Fact]
    public async Task ArchiveRow_AtAnOlderVersion_ReturnsAConflict_AndLeavesTheRowLive() {
        SkipUnlessAvailable();
        var atThree = await StoreOrderAsync(version: 3);
        await using (var other = NewSession())
            (await other.UpdateAsync(atThree with { Customer = "Changed" }, Ct)).IsSuccess.Should().BeTrue();

        await using var session = NewSession();
        var result = await session.ArchiveAsync(atThree, Stamp(), Ct);

        result.Error!.Code.Should().Be(ErrorCodes.ConcurrencyConflict);
        (await LoadOrderAsync(atThree.Id))!.Version.Should().Be(4);
        (await LoadArchivedAsync(atThree.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task ArchiveRow_NoRowWithTheKey_ReturnsNotFound() {
        SkipUnlessAvailable();
        var order = new ArchiveOrder { Id = Guid.CreateVersion7(), Customer = "Nobody" };

        await using var session = NewSession();
        var result = await session.ArchiveAsync(order, Stamp(), Ct);

        result.Error!.Kind.Should().Be(ErrorKind.NotFound);
    }

    // ---- Restore an archived row ---------------------------------------------------------------------

    [Fact]
    public async Task RestoreByKey_ArchivedRow_MovesItBack_AsItWasArchived() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(version: 2);
        await using var session = NewSession();
        await session.ArchiveAsync(ArchiveOrder.ByKey(order.Id), Stamp(), Ct);

        var restored = await session.RestoreAsync(ArchiveOrder.ByKey(order.Id), Ct);

        restored.Should().BeTrue();
        (await LoadOrderAsync(order.Id)).Should().Be(order);
        (await LoadArchivedAsync(order.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task RestoreByKey_NoArchivedRow_AnswersFalse() {
        SkipUnlessAvailable();

        await using var session = NewSession();
        var restored = await session.RestoreAsync(ArchiveOrder.ByKey(Guid.CreateVersion7()), Ct);

        restored.Should().BeFalse();
    }

    [Fact]
    public async Task RestoreByKey_ALiveRowHasTheKeyAgain_Fails_AndMovesNothing() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync();
        await using var session = NewSession();
        await session.ArchiveAsync(ArchiveOrder.ByKey(order.Id), Stamp(), Ct);
        var again = await session.InsertAsync(order with { Customer = "Again" }, Ct);

        var restore = async () => await session.RestoreAsync(ArchiveOrder.ByKey(order.Id), Ct);

        await restore.Should().ThrowAsync<DbException>();
        (await LoadOrderAsync(order.Id)).Should().Be(again);
        (await LoadArchivedAsync(order.Id)).Should().ContainSingle();
    }

    [Fact]
    public async Task FindArchived_AKeyArchivedTwice_ReturnsBothRows_TheNewestFirst() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync("First");
        var earlier = new SqlArchiveStamp(Now().AddMinutes(-5), "ada");
        var later = new SqlArchiveStamp(Now(), "grace");
        await using var session = NewSession();
        await session.ArchiveAsync(ArchiveOrder.ByKey(order.Id), earlier, Ct);
        var second = await session.InsertAsync(order with { Customer = "Second" }, Ct);
        await session.ArchiveAsync(ArchiveOrder.ByKey(order.Id), later, Ct);

        var archived = await session.FindArchivedAsync(ArchiveOrder.ByKey(order.Id), Ct);

        archived.Should().Equal(
            new ArchiveOrderArchived(second, later.ArchivedAt, "grace"),
            new ArchiveOrderArchived(order, earlier.ArchivedAt, "ada"));
    }

    [Fact]
    public async Task AnArchivedRow_InsertedByHand_IsReadByKey() {
        SkipUnlessAvailable();
        var order = new ArchiveOrder { Id = Guid.CreateVersion7(), Customer = "Imported", Version = 7 };
        var row = new ArchiveOrderArchived(order, Now(), "import");

        await using var session = NewSession();
        await session.InsertAsync(row, Ct);

        (await LoadArchivedAsync(order.Id)).Should().Equal(row);
    }

    // ---- Archive a row with its children -------------------------------------------------------------

    [Fact]
    public async Task ArchiveWhere_TheChildRowsOfAnOrder_MovesThemInOneCall_AndLeavesOtherOrdersRows() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync();
        var other = Guid.CreateVersion7();
        await using var session = NewSession();
        await session.InsertAsync(new ArchiveOrderLine { OrderId = order.Id, Line = 1, Sku = "a" }, Ct);
        await session.InsertAsync(new ArchiveOrderLine { OrderId = order.Id, Line = 2, Sku = "b" }, Ct);
        await session.InsertAsync(new ArchiveOrderLine { OrderId = other, Line = 1, Sku = "c" }, Ct);
        var stamp = Stamp();

        IUnitOfWork unitOfWork = session;
        await using (var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            (await session.ArchiveWhereAsync<ArchiveOrderLine>($"order_id = {order.Id}", stamp, Ct)).Should().Be(2);
            (await session.ArchiveAsync(ArchiveOrder.ByKey(order.Id), stamp, Ct)).Should().BeTrue();
            await scope.CommitAsync(Ct);
        }

        (await session.FindAsync(ArchiveOrderLine.ByKey(order.Id, 1), Ct)).Should().BeNull();
        (await session.FindAsync(ArchiveOrderLine.ByKey(other, 1), Ct)).Should().NotBeNull();
        var lines = await session.FindArchivedAsync(ArchiveOrderLine.ByKey(order.Id, 2), Ct);
        lines.Should().Equal(new ArchiveOrderLineArchived(
            new ArchiveOrderLine { OrderId = order.Id, Line = 2, Sku = "b" }, stamp.ArchivedAt, "ada"));
    }

    [Fact]
    public async Task RestoreWhere_TheChildRowsOfAnOrder_MovesThemBack() {
        SkipUnlessAvailable();
        var orderId = Guid.CreateVersion7();
        await using var session = NewSession();
        await session.InsertAsync(new ArchiveOrderLine { OrderId = orderId, Line = 1, Sku = "a" }, Ct);
        await session.InsertAsync(new ArchiveOrderLine { OrderId = orderId, Line = 2, Sku = "b" }, Ct);
        await session.ArchiveWhereAsync<ArchiveOrderLine>($"order_id = {orderId}", Stamp(), Ct);

        var restored = await session.RestoreWhereAsync<ArchiveOrderLine>($"order_id = {orderId}", Ct);

        restored.Should().Be(2);
        (await session.FindAsync(ArchiveOrderLine.ByKey(orderId, 2), Ct)).Should()
            .Be(new ArchiveOrderLine { OrderId = orderId, Line = 2, Sku = "b" });
        (await session.FindArchivedAsync(ArchiveOrderLine.ByKey(orderId, 1), Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task ArchiveWhere_AnEmptyPredicate_FailsBeforeAnythingIsSent() {
        SkipUnlessAvailable();
        await using var session = NewSession();

        var archive = async () => await session.ArchiveWhereAsync<ArchiveOrderLine>(SqlStatement.Empty, Stamp(), Ct);
        var restore = async () => await session.RestoreWhereAsync<ArchiveOrderLine>(SqlStatement.Empty, Ct);

        await archive.Should().ThrowAsync<ArgumentException>();
        await restore.Should().ThrowAsync<ArgumentException>();
    }

    // ---- Values the database assigns -----------------------------------------------------------------

    [Fact]
    public async Task ArchiveAndRestore_AKeyTheDatabaseAssigned_KeepTheKey_AndRecomputeAComputedColumn() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var stored = await session.InsertAsync(new ArchiveEvent { Name = "started" }, Ct);

        await session.ArchiveAsync(ArchiveEvent.ByKey(stored.Id), Stamp(), Ct);
        var archived = await session.FindArchivedAsync(ArchiveEvent.ByKey(stored.Id), Ct);
        await session.RestoreAsync(ArchiveEvent.ByKey(stored.Id), Ct);

        archived.Should().ContainSingle().Which.ArchiveEvent.Should().Be(stored);
        (await session.FindAsync(ArchiveEvent.ByKey(stored.Id), Ct)).Should().Be(stored);
        // The database assigns the next key past the restored one, not the restored one again.
        var next = await session.InsertAsync(new ArchiveEvent { Name = "next" }, Ct);
        next.Id.Should().NotBe(stored.Id);
    }

    // ---- Keep archived rows for a period -------------------------------------------------------------

    [Fact]
    public async Task PurgeExpired_DeletesTheRowsArchivedBeforeTheRetention_AndKeepsTheRest() {
        SkipUnlessAvailable();
        var now = Now();
        await using var session = NewSession();
        var expired = await session.InsertAsync(new ArchiveEvent { Name = "expired" }, Ct);
        var kept = await session.InsertAsync(new ArchiveEvent { Name = "kept" }, Ct);
        await session.ArchiveAsync(ArchiveEvent.ByKey(expired.Id), new SqlArchiveStamp(now.AddDays(-31), null), Ct);
        await session.ArchiveAsync(ArchiveEvent.ByKey(kept.Id), new SqlArchiveStamp(now.AddDays(-29), null), Ct);

        var purged = await ArchiveEventArchived.PurgeExpiredAsync(session, now, Ct);

        purged.Should().BeGreaterThanOrEqualTo(1);
        ArchiveEventArchived.Retention.Should().Be(TimeSpan.FromDays(30));
        (await session.FindArchivedAsync(ArchiveEvent.ByKey(expired.Id), Ct)).Should().BeEmpty();
        (await session.FindArchivedAsync(ArchiveEvent.ByKey(kept.Id), Ct)).Should().ContainSingle();
    }
}
