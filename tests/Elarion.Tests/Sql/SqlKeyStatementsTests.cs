using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Testing;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The acceptance scenarios of spec 0010 (key statements on the SQL tier), run against every supported database by
/// a derived class: one test per scenario, named after it. The scenario that needs PostgreSQL's <c>xmin</c> lives in
/// the PostgreSQL class.
/// </summary>
public abstract class SqlKeyStatementsTests {
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract bool IsAvailable { get; }

    protected abstract string SkipReason { get; }

    /// <summary>A scoped session over the database, as a handler gets one.</summary>
    private protected abstract SqlSession NewSession();

    private void SkipUnlessAvailable() {
        Assert.SkipUnless(IsAvailable, SkipReason);
    }

    private async Task<KeyOrder> StoreOrderAsync(int version = 0) {
        var order = new KeyOrder {
            Id = Guid.CreateVersion7(),
            Customer = "Ada",
            Status = KeyOrderStatus.Open,
            ShippedAt = null,
            Version = version
        };
        await using var session = NewSession();
        return await session.InsertAsync(order, Ct);
    }

    private async Task<KeyOrder?> LoadOrderAsync(Guid id) {
        await using var session = NewSession();
        return await session.FindAsync(KeyOrder.ByKey(id), Ct);
    }

    private static DateTimeOffset Now() {
        var now = DateTimeOffset.UtcNow;
        return new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
    }

    // ---- Load one row, change it and save it ----------------------------------------------------------

    [Fact]
    public async Task FindByKey_ReturnsTheStoredOrder() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync();

        await using var session = NewSession();
        var found = await session.FindAsync(KeyOrder.ByKey(order.Id), Ct);

        found.Should().Be(order);
    }

    [Fact]
    public async Task FindByKey_NoOrderWithTheId_ReturnsNothing() {
        SkipUnlessAvailable();

        await using var session = NewSession();
        var found = await session.FindAsync(KeyOrder.ByKey(Guid.CreateVersion7()), Ct);

        found.Should().BeNull();
    }

    [Fact]
    public async Task UpdateRow_WritesEveryColumnButKeyAndVersion_AndReturnsTheStoredRow() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync();
        var shippedAt = Now();

        await using var session = NewSession();
        var loaded = (await session.FindAsync(KeyOrder.ByKey(order.Id), Ct))!;
        var result = await session.UpdateAsync(
            loaded with { Customer = "Grace", Status = KeyOrderStatus.Shipped, ShippedAt = shippedAt }, Ct);

        var expected = order with {
            Customer = "Grace", Status = KeyOrderStatus.Shipped, ShippedAt = shippedAt, Version = order.Version + 1
        };
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(expected);
        (await LoadOrderAsync(order.Id)).Should().Be(expected);
    }

    [Fact]
    public async Task UpdateRow_OrderNotStored_ReturnsNotFound_AndWritesNothing() {
        SkipUnlessAvailable();
        var order = new KeyOrder { Id = Guid.CreateVersion7(), Customer = "Nobody" };

        await using var session = NewSession();
        var result = await session.UpdateAsync(order, Ct);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Kind.Should().Be(ErrorKind.NotFound);
        (await LoadOrderAsync(order.Id)).Should().BeNull();
    }

    [Fact]
    public async Task FindByKey_CompositeKey_ReturnsTheRowWithBothValues() {
        SkipUnlessAvailable();
        var orderId = Guid.CreateVersion7();
        await using var session = NewSession();
        await session.InsertAsync(new KeyOrderLine { OrderId = orderId, Line = 1, Sku = "a", Quantity = 1 }, Ct);
        var second = await session.InsertAsync(
            new KeyOrderLine { OrderId = orderId, Line = 2, Sku = "b", Quantity = 2 }, Ct);

        var found = await session.FindAsync(KeyOrderLine.ByKey(orderId, 2), Ct);

        found.Should().Be(second);
    }

    [Fact]
    public async Task KeyStatements_InARolledBackTransaction_LeaveTheStoredRowsAsBefore() {
        SkipUnlessAvailable();
        var updated = await StoreOrderAsync();
        var deleted = await StoreOrderAsync();
        var changed = await StoreOrderAsync();
        var country = new KeyCountry { Code = "R" + Guid.CreateVersion7().ToString("N")[..8], Name = "Before" };
        await using (var setup = NewSession()) await setup.InsertAsync(country, Ct);

        await using (var session = NewSession()) {
            IUnitOfWork unitOfWork = session;
            await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            var inserted = await session.InsertAsync(
                new KeyOrder { Id = Guid.CreateVersion7(), Customer = "Inserted" }, Ct);
            (await session.UpdateAsync(updated with { Customer = "Changed" }, Ct)).IsSuccess.Should().BeTrue();
            (await session.DeleteAsync(KeyOrder.ByKey(deleted.Id), Ct)).Should().BeTrue();
            (await session.UpdateAsync(KeyOrder.ByKey(changed.Id), KeyOrder.Set.Customer("Changed"))).Should()
                .BeTrue();
            (await session.OverwriteAsync(country with { Name = "Changed" }, Ct)).IsSuccess.Should().BeTrue();
            await session.UpsertAsync(country with { Name = "Upserted" }, Ct);
            // Inside the transaction the statements see their own writes.
            (await session.FindAsync(KeyOrder.ByKey(inserted.Id), Ct)).Should().NotBeNull();
            (await session.FindAsync(KeyCountry.ByKey(country.Code), Ct))!.Name.Should().Be("Upserted");
            await scope.RollbackAsync(Ct);
            (await LoadOrderAsync(inserted.Id)).Should().BeNull();
        }

        (await LoadOrderAsync(updated.Id)).Should().Be(updated);
        (await LoadOrderAsync(deleted.Id)).Should().Be(deleted);
        (await LoadOrderAsync(changed.Id)).Should().Be(changed);
        await using var check = NewSession();
        (await check.FindAsync(KeyCountry.ByKey(country.Code), Ct)).Should().Be(country);
    }

    // ---- Delete one row -------------------------------------------------------------------------------

    [Fact]
    public async Task DeleteByKey_StoredOrder_DeletesItAndAnswersTrue() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync();

        await using var session = NewSession();
        var deleted = await session.DeleteAsync(KeyOrder.ByKey(order.Id), Ct);

        deleted.Should().BeTrue();
        (await LoadOrderAsync(order.Id)).Should().BeNull();
    }

    [Fact]
    public async Task DeleteByKey_NoOrderWithTheId_AnswersFalseWithoutAnError() {
        SkipUnlessAvailable();

        await using var session = NewSession();
        var deleted = await session.DeleteAsync(KeyOrder.ByKey(Guid.CreateVersion7()), Ct);

        deleted.Should().BeFalse();
    }

    // ---- Refuse a lost update -------------------------------------------------------------------------

    [Fact]
    public async Task UpdateRow_LoadedAtTheStoredVersion_IncrementsTheVersion() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(3);

        await using var session = NewSession();
        var result = await session.UpdateAsync(order with { Customer = "Grace" }, Ct);

        result.Value!.Version.Should().Be(4);
        (await LoadOrderAsync(order.Id))!.Version.Should().Be(4);
    }

    [Fact]
    public async Task UpdateRow_LoadedAtAnOlderVersion_ReturnsAConflict_AndLeavesTheRow() {
        SkipUnlessAvailable();
        var atThree = await StoreOrderAsync(3);
        await using (var first = NewSession())
            (await first.UpdateAsync(atThree with { Customer = "First" }, Ct)).IsSuccess.Should().BeTrue();
        var atFour = await LoadOrderAsync(atThree.Id);

        await using var second = NewSession();
        var result = await second.UpdateAsync(atThree with { Customer = "Second" }, Ct);

        result.Error!.Kind.Should().Be(ErrorKind.Conflict);
        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyConflict).And.Be("concurrency.conflict");
        (await LoadOrderAsync(atThree.Id)).Should().Be(atFour);
    }

    [Fact]
    public async Task UpdateRow_RowDeletedSinceItWasLoaded_ReturnsNotFoundNotAConflict() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(3);
        await using (var other = NewSession()) await other.DeleteAsync(KeyOrder.ByKey(order.Id), Ct);

        await using var session = NewSession();
        var result = await session.UpdateAsync(order with { Customer = "Late" }, Ct);

        result.Error!.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task DeleteRow_LoadedAtAnOlderVersion_ReturnsAConflict_AndKeepsTheRow() {
        SkipUnlessAvailable();
        var atThree = await StoreOrderAsync(3);
        await using (var other = NewSession()) await other.UpdateAsync(atThree with { Customer = "Other" }, Ct);

        await using var session = NewSession();
        var result = await session.DeleteAsync(atThree, Ct);

        result.Error!.Kind.Should().Be(ErrorKind.Conflict);
        result.Error.Code.Should().Be(ErrorCodes.ConcurrencyConflict);
        (await LoadOrderAsync(atThree.Id)).Should().NotBeNull();
    }

    [Fact]
    public async Task DeleteRow_LoadedAtTheStoredVersion_DeletesIt() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(3);

        await using var session = NewSession();
        var result = await session.DeleteAsync(order, Ct);

        result.IsSuccess.Should().BeTrue();
        (await LoadOrderAsync(order.Id)).Should().BeNull();
    }

    [Fact]
    public async Task DeleteRow_RowAlreadyDeleted_ReturnsNotFound() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(3);
        await using (var other = NewSession()) await other.DeleteAsync(KeyOrder.ByKey(order.Id), Ct);

        await using var session = NewSession();
        var result = await session.DeleteAsync(order, Ct);

        result.Error!.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task DeleteByKey_VersionedRecord_DeletesWhateverTheVersion() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(3);
        await using (var other = NewSession()) await other.UpdateAsync(order with { Customer = "Other" }, Ct);

        await using var session = NewSession();
        var deleted = await session.DeleteAsync(KeyOrder.ByKey(order.Id), Ct);

        deleted.Should().BeTrue();
        (await LoadOrderAsync(order.Id)).Should().BeNull();
    }

    [Fact]
    public async Task UpdateRow_ManyCallersFromTheSameLoadedState_ExactlyOneSucceeds() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(3);
        const int callers = 8;

        var results = await ConcurrentCalls.RunAsync(callers, async (caller, ct) => {
            await using var session = NewSession();
            return await session.UpdateAsync(order with { Customer = "Caller " + caller }, ct);
        }, Ct);

        results.Count(result => result.IsSuccess).Should().Be(1);
        results.Where(result => !result.IsSuccess)
            .Should().AllSatisfy(result => result.Error!.Code.Should().Be(ErrorCodes.ConcurrencyConflict));
        var stored = await LoadOrderAsync(order.Id);
        stored.Should().Be(results.Single(result => result.IsSuccess).Value);
        stored!.Version.Should().Be(4);
    }

    // ---- Save an edit a person made -------------------------------------------------------------------

    [Fact]
    public async Task FindWithVersion_CommandCarriesTheStoredVersion_ReturnsTheOrder() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(3);

        await using var session = NewSession();
        var result = await session.FindAsync(KeyOrder.ByKey(order.Id), 3, Ct);

        result.Value.Should().Be(order);
    }

    [Fact]
    public async Task FindWithVersion_CommandCarriesAnOlderVersion_ReturnsAConflict() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(4);

        await using var session = NewSession();
        var result = await session.FindAsync(KeyOrder.ByKey(order.Id), 3, Ct);

        result.Error!.Kind.Should().Be(ErrorKind.Conflict);
        result.Error.Code.Should().Be("concurrency.conflict");
    }

    [Fact]
    public async Task FindWithVersion_NoOrderWithTheId_ReturnsNotFound() {
        SkipUnlessAvailable();

        await using var session = NewSession();
        var result = await session.FindAsync(KeyOrder.ByKey(Guid.CreateVersion7()), 3, Ct);

        result.Error!.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task FindWithVersion_RowChangedBeforeTheSave_UpdateReturnsAConflict() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(3);

        await using var session = NewSession();
        var found = await session.FindAsync(KeyOrder.ByKey(order.Id), 3, Ct);
        await using (var other = NewSession())
            await other.UpdateAsync(KeyOrder.ByKey(order.Id), KeyOrder.Set.Customer("Other"));
        var result = await session.UpdateAsync(found.Value! with { Customer = "Mine" }, Ct);

        result.Error!.Code.Should().Be(ErrorCodes.ConcurrencyConflict);
    }

    // ---- Overwrite a row of a record without a version ------------------------------------------------

    [Fact]
    public async Task Overwrite_StoredCountry_WritesEveryNonKeyColumnWhateverWasWrittenSince() {
        SkipUnlessAvailable();
        var country = new KeyCountry { Code = "O" + Guid.CreateVersion7().ToString("N")[..8], Name = "Read" };
        await using var session = NewSession();
        await session.InsertAsync(country, Ct);
        await using (var other = NewSession())
            await other.UpdateAsync(KeyCountry.ByKey(country.Code), KeyCountry.Set.Name("Written since"));

        var result = await session.OverwriteAsync(country with { Name = "Overwritten" }, Ct);

        result.Value.Should().Be(country with { Name = "Overwritten" });
        (await session.FindAsync(KeyCountry.ByKey(country.Code), Ct))!.Name.Should().Be("Overwritten");
    }

    [Fact]
    public async Task Overwrite_NoCountryWithTheKey_ReturnsNotFound_AndWritesNothing() {
        SkipUnlessAvailable();
        var country = new KeyCountry { Code = "N" + Guid.CreateVersion7().ToString("N")[..8], Name = "Nowhere" };

        await using var session = NewSession();
        var result = await session.OverwriteAsync(country, Ct);

        result.Error!.Kind.Should().Be(ErrorKind.NotFound);
        (await session.FindAsync(KeyCountry.ByKey(country.Code), Ct)).Should().BeNull();
    }

    // ---- Let the database assign a value --------------------------------------------------------------

    [Fact]
    public async Task Insert_KeyTheDatabaseAssigns_ReturnsTheRowWithTheAssignedKey() {
        SkipUnlessAvailable();

        await using var session = NewSession();
        var first = await session.InsertAsync(new KeyEvent { Name = "first" }, Ct);
        var second = await session.InsertAsync(new KeyEvent { Name = "second" }, Ct);

        first.Id.Should().BePositive();
        second.Id.Should().NotBe(first.Id);
        (await session.FindAsync(KeyEvent.ByKey(second.Id), Ct)).Should().Be(second);
    }

    [Fact]
    public async Task Insert_ColumnWithADefault_ReturnsTheDefaultTheDatabaseStored() {
        SkipUnlessAvailable();

        await using var session = NewSession();
        var inserted = await session.InsertAsync(new KeyEvent { Name = "defaulted", Source = "ignored" }, Ct);

        inserted.Source.Should().Be("system");
        inserted.NameLength.Should().Be("defaulted".Length);
    }

    [Fact]
    public async Task Overwrite_ColumnTheDatabaseRecomputes_ReturnsTheNewValue() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var inserted = await session.InsertAsync(new KeyEvent { Name = "abc" }, Ct);

        var result = await session.OverwriteAsync(inserted with { Name = "abcdef", NameLength = 99 }, Ct);

        result.Value!.NameLength.Should().Be(6);
        result.Value.Name.Should().Be("abcdef");
    }

    [Fact]
    public async Task Insert_RecordWithoutGeneratedColumns_ReturnsTheRowItWasGiven() {
        SkipUnlessAvailable();
        var order = new KeyOrder { Id = Guid.CreateVersion7(), Customer = "Given", Version = 7 };

        await using var session = NewSession();
        var inserted = await session.InsertAsync(order, Ct);

        inserted.Should().BeSameAs(order);
    }

    [Fact]
    public async Task InsertMany_GeneratedColumns_AreNotSent() {
        SkipUnlessAvailable();

        await using var session = NewSession();
        var written = await session.InsertManyAsync(
            [new KeyEvent { Id = 0, Name = "many-1" }, new KeyEvent { Id = 0, Name = "many-2" }], cancellationToken: Ct);

        written.Should().Be(2);
    }

    // ---- Change single columns of a row ---------------------------------------------------------------

    [Fact]
    public async Task UpdateByKeyWithAssignments_ChangesTheNamedColumnsOnly_AndAnswersTrue() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync();
        var now = Now();

        await using var session = NewSession();
        var existed = await session.UpdateAsync(
            KeyOrder.ByKey(order.Id), KeyOrder.Set.Status(KeyOrderStatus.Shipped), KeyOrder.Set.ShippedAt(now));

        existed.Should().BeTrue();
        (await LoadOrderAsync(order.Id)).Should().Be(
            order with { Status = KeyOrderStatus.Shipped, ShippedAt = now, Version = order.Version + 1 });
    }

    [Fact]
    public async Task UpdateByKeyWithAssignments_NoOrderWithTheId_AnswersFalse() {
        SkipUnlessAvailable();

        await using var session = NewSession();
        var existed = await session.UpdateAsync(
            KeyOrder.ByKey(Guid.CreateVersion7()), [KeyOrder.Set.Status(KeyOrderStatus.Shipped)], Ct);

        existed.Should().BeFalse();
    }

    [Fact]
    public async Task UpdateByKeyWithAssignments_IncrementsTheVersion_SoAnOlderHolderGetsAConflict() {
        SkipUnlessAvailable();
        var atThree = await StoreOrderAsync(3);

        await using var session = NewSession();
        await session.UpdateAsync(KeyOrder.ByKey(atThree.Id), KeyOrder.Set.Status(KeyOrderStatus.Shipped));
        var result = await session.UpdateAsync(atThree with { Customer = "Stale" }, Ct);

        (await LoadOrderAsync(atThree.Id))!.Version.Should().Be(4);
        result.Error!.Code.Should().Be(ErrorCodes.ConcurrencyConflict);
    }

    [Fact]
    public async Task UpdateRowWithAssignments_LoadedAtAnOlderVersion_ReturnsAConflict_AndWritesNothing() {
        SkipUnlessAvailable();
        var atThree = await StoreOrderAsync(3);
        await using (var other = NewSession()) await other.UpdateAsync(atThree with { Customer = "Other" }, Ct);
        var atFour = await LoadOrderAsync(atThree.Id);

        await using var session = NewSession();
        var result = await session.UpdateAsync(atThree, KeyOrder.Set.Status(KeyOrderStatus.Shipped));

        result.Error!.Code.Should().Be(ErrorCodes.ConcurrencyConflict);
        (await LoadOrderAsync(atThree.Id)).Should().Be(atFour);
    }

    [Fact]
    public async Task UpdateRowWithAssignments_LoadedAtTheStoredVersion_ChangesThatColumnOnly() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(3);

        await using var session = NewSession();
        // The row's other values are not written: only its key and version are used.
        var result = await session.UpdateAsync(
            order with { Customer = "Not written" }, KeyOrder.Set.Status(KeyOrderStatus.Shipped));

        var expected = order with { Status = KeyOrderStatus.Shipped, Version = 4 };
        result.Value.Should().Be(expected);
        (await LoadOrderAsync(order.Id)).Should().Be(expected);
    }

    [Fact]
    public async Task UpdateRowWithAssignments_RowDeleted_ReturnsNotFound() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync(3);
        await using (var other = NewSession()) await other.DeleteAsync(KeyOrder.ByKey(order.Id), Ct);

        await using var session = NewSession();
        var result = await session.UpdateAsync(order, KeyOrder.Set.Status(KeyOrderStatus.Shipped));

        result.Error!.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task UpdateWithAssignments_NamingNoColumnOrOneTwice_FailsBeforeAnyStatementIsSent() {
        SkipUnlessAvailable();
        var order = await StoreOrderAsync();
        await using var session = NewSession();

        var none = async () => await session.UpdateAsync(KeyOrder.ByKey(order.Id));
        var twice = async () => await session.UpdateAsync(
            KeyOrder.ByKey(order.Id), KeyOrder.Set.Customer("a"), KeyOrder.Set.Customer("b"));
        var noneByRow = async () => await session.UpdateAsync(order, Array.Empty<SqlAssignment<KeyOrder>>());
        var defaultAssignment = async () => await session.UpdateAsync(
            KeyOrder.ByKey(order.Id), default(SqlAssignment<KeyOrder>));

        await none.Should().ThrowAsync<ArgumentException>().WithMessage("*at least one column*");
        await twice.Should().ThrowAsync<ArgumentException>().WithMessage("*'customer' twice*");
        await noneByRow.Should().ThrowAsync<ArgumentException>();
        await defaultAssignment.Should().ThrowAsync<ArgumentException>();
        (await LoadOrderAsync(order.Id)).Should().Be(order);
    }

    // ---- Insert a row or replace the one with its key -------------------------------------------------

    [Fact]
    public async Task Upsert_NoRowWithTheKey_StoresTheRow() {
        SkipUnlessAvailable();
        var line = new KeyOrderLine { OrderId = Guid.CreateVersion7(), Line = 1, Sku = "new", Quantity = 1 };

        await using var session = NewSession();
        var stored = await session.UpsertAsync(line, Ct);

        stored.Should().Be(line);
        (await session.FindAsync(KeyOrderLine.ByKey(line.OrderId, 1), Ct)).Should().Be(line);
    }

    [Fact]
    public async Task Upsert_RowWithTheKey_ReplacesEveryNonKeyColumn() {
        SkipUnlessAvailable();
        var line = new KeyOrderLine { OrderId = Guid.CreateVersion7(), Line = 1, Sku = "old", Quantity = 1 };
        await using var session = NewSession();
        await session.InsertAsync(line, Ct);

        await session.UpsertAsync(line with { Sku = "new", Quantity = 5 }, Ct);

        (await session.FindAsync(KeyOrderLine.ByKey(line.OrderId, 1), Ct))
            .Should().Be(line with { Sku = "new", Quantity = 5 });
        (await session.QueryAsync<KeyOrderLine>(
                $"{KeyOrderLine.Select} WHERE order_id = {line.OrderId}", Ct))
            .Should().ContainSingle();
    }
}
