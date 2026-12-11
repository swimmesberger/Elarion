using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The acceptance scenarios of spec 0043 (declared queries) that run, against every supported database by a derived
/// class: the rows of a list, one row or none, the rows changed, the session's transaction, and what listeners see.
/// </summary>
public abstract class SqlDeclaredQueryTests {
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract bool IsAvailable { get; }

    protected abstract string SkipReason { get; }

    /// <summary>A scoped session over the database, as a handler gets one.</summary>
    private protected abstract SqlSession NewSession();

    private protected void SkipUnlessAvailable() {
        Assert.SkipUnless(IsAvailable, SkipReason);
    }

    private protected async Task<KeyOrder> StoreAsync(string customer, KeyOrderStatus status = KeyOrderStatus.Open) {
        await using var session = NewSession();
        return await session.InsertAsync(new KeyOrder { Id = Guid.CreateVersion7(), Customer = customer, Status = status }, Ct);
    }

    private static string Customer() {
        return "c" + Guid.CreateVersion7().ToString("N");
    }

    [Fact]
    public async Task AListQuery_ReadsEveryRowItsValuesSelect() {
        SkipUnlessAvailable();
        var customer = Customer();
        var first = await StoreAsync(customer);
        var second = await StoreAsync(customer);
        await StoreAsync(customer, KeyOrderStatus.Shipped);
        await StoreAsync(Customer());

        await using var session = NewSession();
        var rows = await KeyOrderQueries.OfCustomerAsync(session, customer, KeyOrderStatus.Open, Ct);

        // Two version 7 ids made in one millisecond are in no order, so the rows are compared as a set.
        rows.Should().BeEquivalentTo([first, second]);
    }

    [Fact]
    public async Task AOneRowQuery_ReadsTheRow_OrNullWhenNoneMatches() {
        SkipUnlessAvailable();
        var stored = await StoreAsync(Customer());

        await using var session = NewSession();
        (await KeyOrderQueries.FindAsync(session, stored.Id, Ct)).Should().Be(stored);
        (await KeyOrderQueries.FindAsync(session, Guid.CreateVersion7(), Ct)).Should().BeNull();
    }

    [Fact]
    public async Task AOneRowQuery_ThatReadsTwoRows_Throws() {
        SkipUnlessAvailable();
        var customer = Customer();
        await StoreAsync(customer);
        await StoreAsync(customer);

        await using var session = NewSession();
        var read = () => KeyOrderQueries.OnlyOfCustomerAsync(session, customer, Ct);

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*more than one row*");
    }

    [Fact]
    public async Task ARowsChangedQuery_AnswersTheCount_BindingANameUsedTwiceOnce_AndANull() {
        SkipUnlessAvailable();
        var customer = Customer();
        var first = await StoreAsync(customer);
        await StoreAsync(customer);
        var shippedAt = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.FromHours(1));

        await using var session = NewSession();
        (await KeyOrderQueries.ShipAsync(session, customer, KeyOrderStatus.Shipped, shippedAt, Ct)).Should().Be(2);
        (await KeyOrderQueries.FindAsync(session, first.Id, Ct))!.ShippedAt.Should().Be(shippedAt);

        (await KeyOrderQueries.ShipAsync(session, customer, KeyOrderStatus.Open, null, Ct)).Should().Be(2);
        var reset = (await KeyOrderQueries.FindAsync(session, first.Id, Ct))!;
        reset.ShippedAt.Should().BeNull();
        reset.Status.Should().Be(KeyOrderStatus.Open);
    }

    [Fact]
    public async Task ADeclaredQuery_RunsInTheSessionsTransaction() {
        SkipUnlessAvailable();
        var customer = Customer();
        var stored = await StoreAsync(customer);

        await using (var session = NewSession()) {
            IUnitOfWork unitOfWork = session;
            await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await KeyOrderQueries.ShipAsync(session, customer, KeyOrderStatus.Shipped, null, Ct)).Should().Be(1);
            (await KeyOrderQueries.FindAsync(session, stored.Id, Ct))!.Status.Should().Be(KeyOrderStatus.Shipped);
            await scope.RollbackAsync(Ct);
        }

        await using var after = NewSession();
        (await KeyOrderQueries.FindAsync(after, stored.Id, Ct))!.Status.Should().Be(KeyOrderStatus.Open);
    }

    [Fact]
    public async Task AListener_SeesTheQueryAsWritten_WithItsParametersNamed() {
        SkipUnlessAvailable();
        var customer = Customer();
        await StoreAsync(customer);
        var listener = new Listener(customer);

        await using var session = NewSession();
        using (SqlCommandListeners.Add(listener))
            await KeyOrderQueries.OfCustomerAsync(session, customer, KeyOrderStatus.Open, Ct);

        listener.Text.Should().Contain("WHERE customer = @customer AND status = @status");
        listener.Names.Select(name => name.TrimStart('@')).Should().Equal("customer", "status");
    }

    private sealed class Listener(string customer) : ISqlCommandListener {
        public string Text { get; private set; } = "";

        public List<string> Names { get; } = [];

        public void OnCommand(DbCommand command) {
            if (command.Parameters.Count == 0 || !Equals(command.Parameters[0].Value, customer)) return;

            Text = command.CommandText;
            foreach (DbParameter parameter in command.Parameters) Names.Add(parameter.ParameterName);
        }
    }
}
