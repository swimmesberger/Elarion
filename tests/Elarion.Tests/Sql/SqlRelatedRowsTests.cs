using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Testing;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The acceptance scenarios of spec 0030 (rows and children by keys) that hold on every supported database, run by a
/// derived class per database; the scenario that needs PostgreSQL's row locks lives in the PostgreSQL class.
/// </summary>
public abstract class SqlRelatedRowsTests {
    protected const int Callers = 8;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract bool IsAvailable { get; }

    protected abstract string SkipReason { get; }

    /// <summary>A scoped session over the database, as a handler gets one.</summary>
    private protected abstract SqlSession NewSession();

    protected void SkipUnlessAvailable() {
        Assert.SkipUnless(IsAvailable, SkipReason);
    }

    protected async Task<List<KeyOrder>> StoreOrdersAsync(int count) {
        await using var session = NewSession();
        var orders = new List<KeyOrder>();
        for (var i = 0; i < count; i++)
            orders.Add(await session.InsertAsync(new KeyOrder {
                Id = Guid.CreateVersion7(), Customer = "Customer " + i, Status = KeyOrderStatus.Open
            }, Ct));

        return orders;
    }

    /// <summary>Runs <paramref name="work"/> in a unit of work on a new session and commits it.</summary>
    private protected async Task<T> CommitAsync<T>(
        Func<SqlSession, CancellationToken, Task<T>> work, CancellationToken ct) {
        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, ct);
        var result = await work(session, ct);
        await scope.CommitAsync(ct);
        return result;
    }

    // Both databases order a uuid as its text: PostgreSQL by its bytes, SQLite by the text it stores.
    private static List<KeyOrder> InKeyOrder(IEnumerable<KeyOrder> orders) {
        return [.. orders.OrderBy(static order => order.Id.ToString(), StringComparer.Ordinal)];
    }

    // ---- Rows by keys ----------------------------------------------------------------------------------

    [Fact]
    public async Task FindMany_ReturnsTheRowsWithTheKeysInKeyOrder_LeavingOutAMissingKeyAndADuplicate() {
        SkipUnlessAvailable();
        var orders = await StoreOrdersAsync(4);
        var asked = new[] { orders[3].Id, Guid.CreateVersion7(), orders[0].Id, orders[2].Id, orders[0].Id };

        await using var session = NewSession();
        var found = await session.FindManyAsync(KeyOrder.ByKeys(asked), Ct);

        found.Should().Equal(InKeyOrder([orders[0], orders[2], orders[3]]));
    }

    [Fact]
    public async Task FindMany_NoKeys_ReturnsNoRow() {
        SkipUnlessAvailable();

        await using var session = NewSession();
        var found = await session.FindManyAsync(KeyOrder.ByKeys([]), Ct);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task FindMany_CompositeKeys_ReturnsTheRowsWithBothValues() {
        SkipUnlessAvailable();
        var order = (await StoreOrdersAsync(1))[0];
        await using var session = NewSession();
        var lines = new List<KeyOrderLine>();
        for (var line = 1; line <= 3; line++)
            lines.Add(await session.InsertAsync(
                new KeyOrderLine { OrderId = order.Id, Line = line, Sku = "sku-" + line, Quantity = line }, Ct));

        var found = await session.FindManyAsync(
            [KeyOrderLine.ByKey(order.Id, 3), KeyOrderLine.ByKey(order.Id, 1), KeyOrderLine.ByKey(order.Id, 9)], Ct);

        found.Should().Equal(lines[0], lines[2]);
    }

    [Fact]
    public async Task FindMany_ConvertedKey_BindsTheConvertedValues() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var first = await session.InsertAsync(new KeyTicket { Id = new KeyTicketId(Guid.CreateVersion7()), Title = "a" }, Ct);
        await session.InsertAsync(new KeyTicket { Id = new KeyTicketId(Guid.CreateVersion7()), Title = "b" }, Ct);

        var found = await session.FindManyAsync(KeyTicket.ByKeys([first.Id]), Ct);

        found.Should().Equal(first);
    }

    [Fact]
    public async Task FindManyAndFindChildren_TellTheCommandListenersTheirStatementText() {
        SkipUnlessAvailable();
        var orders = await StoreOrdersAsync(2);
        await using var session = NewSession();
        var listener = new TextListener(await session.GetConnectionAsync(Ct));
        using (SqlCommandListeners.Add(listener)) {
            await session.FindManyAsync(KeyOrder.ByKeys(orders.Select(static order => order.Id)), Ct);
            await session.FindChildrenAsync(KeyOrderLine.ForeignKeys.KeyOrder, orders, Ct);
        }

        listener.Texts.Should().SatisfyRespectively(
            text => text.Should().StartWith("SELECT ").And.Contain(" FROM key_orders WHERE id "),
            text => text.Should().StartWith("SELECT ").And.Contain(" FROM key_order_lines WHERE order_id "));
    }

    private sealed class TextListener(System.Data.Common.DbConnection connection) : ISqlCommandListener {
        public List<string> Texts { get; } = [];

        // The listeners are process-wide; only this session's connection is this test's.
        public void OnCommand(System.Data.Common.DbCommand command) {
            if (ReferenceEquals(command.Connection, connection)) lock (Texts) Texts.Add(command.CommandText);
        }
    }

    // ---- Children by keys ------------------------------------------------------------------------------

    [Fact]
    public async Task FindChildren_GroupsTheLinesOfEachOrderInKeyOrder_AndAnOrderWithoutLinesHasNone() {
        SkipUnlessAvailable();
        var orders = await StoreOrdersAsync(3);
        await using var session = NewSession();
        var lines = new List<KeyOrderLine>();
        foreach (var (order, count) in new[] { (orders[0], 2), (orders[1], 3) })
            for (var line = count; line >= 1; line--)
                lines.Add(await session.InsertAsync(
                    new KeyOrderLine { OrderId = order.Id, Line = line, Sku = "sku", Quantity = line }, Ct));

        var children = await session.FindChildrenAsync(KeyOrderLine.ForeignKeys.KeyOrder, orders, Ct);

        children.Should().HaveCount(5);
        children.Of(orders[0]).Select(static line => line.Line).Should().Equal(1, 2);
        children.Of(orders[1]).Select(static line => line.Line).Should().Equal(1, 2, 3);
        children.Of(orders[2]).Should().BeEmpty();
        children.Of(KeyOrder.ByKey(orders[1].Id)).Should().Equal(children.Of(orders[1]));
        children.Of(orders[0]).Should().AllSatisfy(line => lines.Should().Contain(line));
    }

    [Fact]
    public async Task FindChildren_ByParentKeys_LoadsTheChildrenOfThoseParentsOnly() {
        SkipUnlessAvailable();
        var orders = await StoreOrdersAsync(2);
        await using var session = NewSession();
        foreach (var order in orders)
            await session.InsertAsync(new KeyOrderLine { OrderId = order.Id, Line = 1, Sku = "sku" }, Ct);

        var children = await session.FindChildrenAsync(
            KeyOrderLine.ForeignKeys.KeyOrder, KeyOrder.ByKeys([orders[1].Id]), Ct);

        children.Should().ContainSingle().Which.OrderId.Should().Be(orders[1].Id);
        children.Of(orders[0]).Should().BeEmpty();
    }

    [Fact]
    public async Task FindChildren_NoParents_ReturnsNoChild() {
        SkipUnlessAvailable();

        await using var session = NewSession();
        var children = await session.FindChildrenAsync(KeyOrderLine.ForeignKeys.KeyOrder, new List<KeyOrder>(), Ct);

        children.Should().BeEmpty();
    }

    [Fact]
    public async Task FindChildren_CompositeForeignKey_GroupsTheNotesOfEachLine() {
        SkipUnlessAvailable();
        var order = (await StoreOrdersAsync(1))[0];
        await using var session = NewSession();
        var first = await session.InsertAsync(new KeyOrderLine { OrderId = order.Id, Line = 1, Sku = "a" }, Ct);
        var second = await session.InsertAsync(new KeyOrderLine { OrderId = order.Id, Line = 2, Sku = "b" }, Ct);
        var note = await session.InsertAsync(
            new KeyLineNote { Id = Guid.CreateVersion7(), OrderId = order.Id, Line = 2, Text = "fragile" }, Ct);

        var notes = await session.FindChildrenAsync(KeyLineNote.ForeignKeys.Line, [first, second], Ct);

        notes.Of(second).Should().Equal(note);
        notes.Of(first).Should().BeEmpty();
    }

    [Fact]
    public async Task FindChildren_ARecordThatIsItsOwnParent_GroupsTheChildCategories() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var root = await session.InsertAsync(new KeyCategory { Id = Guid.CreateVersion7(), Name = "root" }, Ct);
        var child = await session.InsertAsync(
            new KeyCategory { Id = Guid.CreateVersion7(), ParentId = root.Id, Name = "child" }, Ct);
        var grandchild = await session.InsertAsync(
            new KeyCategory { Id = Guid.CreateVersion7(), ParentId = child.Id, Name = "grandchild" }, Ct);

        var level = await session.FindChildrenAsync(KeyCategory.ForeignKeys.Parent, [root], Ct);
        var next = await session.FindChildrenAsync(KeyCategory.ForeignKeys.Parent, level, Ct);

        level.Of(root).Should().Equal(child);
        next.Of(child).Should().Equal(grandchild);
    }

    [Fact]
    public async Task FindChildren_ConvertedForeignKey_GroupsTheCommentsOfEachTicket() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var ticket = await session.InsertAsync(new KeyTicket { Id = new KeyTicketId(Guid.CreateVersion7()), Title = "t" }, Ct);
        var comment = await session.InsertAsync(
            new KeyTicketComment { Id = Guid.CreateVersion7(), TicketId = ticket.Id, Body = "hi" }, Ct);

        var comments = await session.FindChildrenAsync(KeyTicketComment.ForeignKeys.KeyTicket, [ticket], Ct);

        comments.Of(ticket).Should().Equal(comment);
    }

    [Fact]
    public async Task Group_ChildrenLoadedByAStatementOfTheirOwn_KeepsTheirOrderAndLeavesOutANullForeignKey() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var root = await session.InsertAsync(new KeyCategory { Id = Guid.CreateVersion7(), Name = "root" }, Ct);
        var zeta = await session.InsertAsync(
            new KeyCategory { Id = Guid.CreateVersion7(), ParentId = root.Id, Name = "zeta" }, Ct);
        var alpha = await session.InsertAsync(
            new KeyCategory { Id = Guid.CreateVersion7(), ParentId = root.Id, Name = "alpha" }, Ct);

        var loaded = await session.QueryAsync<KeyCategory>(
            $"{KeyCategory.Select} WHERE id IN {new[] { root.Id, zeta.Id, alpha.Id }} ORDER BY name", Ct);
        var grouped = KeyCategory.ForeignKeys.Parent.Group(loaded);

        grouped.Of(root).Should().Equal(alpha, zeta);
        grouped.Should().HaveCount(2, "the root has no parent");
    }

    // ---- Several rows locked by their keys -------------------------------------------------------------

    [Theory]
    [InlineData(RowLockMode.Update)]
    [InlineData(RowLockMode.NoKeyUpdate)]
    [InlineData(RowLockMode.Share)]
    [InlineData(RowLockMode.KeyShare)]
    public async Task FindManyLocked_ReturnsTheRowsInEveryMode(RowLockMode mode) {
        SkipUnlessAvailable();
        var orders = await StoreOrdersAsync(3);

        var found = await CommitAsync(async (session, ct) =>
            await session.FindManyAsync(KeyOrder.ByKeys(orders.Select(static order => order.Id).Reverse()), mode, ct), Ct);

        found.Should().Equal(InKeyOrder(orders));
    }

    [Fact]
    public async Task FindManyLocked_ManyCommandsLockTheSameOrdersListedInDifferentOrders_EveryCommandSucceeds() {
        SkipUnlessAvailable();
        var orders = await StoreOrdersAsync(10);

        var results = await ConcurrentCalls.RunAsync(Callers, (caller, ct) => CommitAsync(async (session, inner) => {
            var listed = orders.Select(static order => order.Id).OrderBy(_ => Random.Shared.Next()).ToList();
            var held = await session.FindManyAsync(KeyOrder.ByKeys(listed), RowLockMode.NoKeyUpdate, inner);
            var saved = 0;
            foreach (var order in held)
                if ((await session.UpdateAsync(order with { Customer = "Caller " + caller }, inner)).IsSuccess)
                    saved++;

            return saved;
        }, ct), Ct);

        results.Should().AllSatisfy(saved => saved.Should().Be(orders.Count));
        await using var check = NewSession();
        (await check.FindManyAsync(KeyOrder.ByKeys(orders.Select(static order => order.Id)), Ct))
            .Should().AllSatisfy(order => order.Version.Should().Be(Callers, "no change was lost"));
    }

    [Fact]
    public async Task FindManyLocked_OutsideATransaction_IsRefused_AlsoForNoKey() {
        SkipUnlessAvailable();
        var orders = await StoreOrdersAsync(1);
        await using var session = NewSession();

        var some = async () => await session.FindManyAsync(KeyOrder.ByKeys([orders[0].Id]), RowLockMode.NoKeyUpdate, Ct);
        var none = async () => await session.FindManyAsync(KeyOrder.ByKeys([]), RowLockMode.NoKeyUpdate, Ct);

        await some.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs a transaction*");
        await none.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs a transaction*");
    }

    [Fact]
    public async Task FindManyLocked_AModeThatIsNoneOfTheFour_IsRefused() {
        SkipUnlessAvailable();

        await CommitAsync(async (session, ct) => {
            var call = async () => await session.FindManyAsync(KeyOrder.ByKeys([Guid.CreateVersion7()]), (RowLockMode)42, ct);
            await call.Should().ThrowAsync<ArgumentOutOfRangeException>();
            return 0;
        }, Ct);
    }
}
