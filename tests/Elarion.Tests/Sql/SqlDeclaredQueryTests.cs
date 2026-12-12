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
public abstract partial class SqlDeclaredQueryTests {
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

    private protected static string Customer() {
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

    [Fact]
    public async Task EveryQueryVariant_AnswersTheRowsOfTheSqlAsWritten_ForEveryCombinationOfValues() {
        SkipUnlessAvailable();
        // Rows of three customers, open and shipped, shipped at two instants or not at all.
        var prefix = "v" + Guid.CreateVersion7().ToString("N")[..12];
        var customers = new[] { prefix + "a", prefix + "b", prefix + "c" };
        var early = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var late = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        await using (var seed = NewSession()) {
            foreach (var customer in customers)
            foreach (var (status, shippedAt) in new (KeyOrderStatus, DateTimeOffset?)[] {
                         (KeyOrderStatus.Open, null), (KeyOrderStatus.Shipped, early), (KeyOrderStatus.Shipped, late)
                     })
                await seed.InsertAsync(new KeyOrder {
                    Id = Guid.CreateVersion7(), Customer = customer, Status = status, ShippedAt = shippedAt
                }, Ct);
        }

        string?[] customerValues = [null, customers[0], prefix + "missing"];
        KeyOrderStatus?[] statusValues = [null, KeyOrderStatus.Open, KeyOrderStatus.Shipped];
        DateTimeOffset?[] instants = [null, late];
        string?[] prefixes = [null, prefix + "b%", "nobody%"];
        var compared = 0;
        var nonEmpty = 0;

        await using var session = NewSession();

        // One after the other: a session runs one command at a time.
        async Task SameRows(Func<Task<List<KeyOrder>>> folded, Func<Task<List<KeyOrder>>> asWritten, string combination) {
            var expected = await asWritten();
            (await folded()).Should().Equal(expected, combination);
            compared++;
            if (expected.Count > 0) nonEmpty++;
        }

        foreach (var customer in customerValues)
        foreach (var status in statusValues) {
            var combination = $"customer {customer ?? "null"}, status {status?.ToString() ?? "null"}";
            await SameRows(() => KeyOrderSearches.FlatAsync(session, customer, status, Ct),
                () => KeyOrderSearches.FlatAsWrittenAsync(session, customer, status, Ct), "flat, " + combination);
            await SameRows(() => KeyOrderSearches.CteAsync(session, customer, status, Ct),
                () => KeyOrderSearches.CteAsWrittenAsync(session, customer, status, Ct), "cte, " + combination);
            foreach (var like in prefixes)
                await SameRows(() => KeyOrderSearches.ShapesAsync(session, customer, status, like, Ct),
                    () => KeyOrderSearches.ShapesAsWrittenAsync(session, customer, status, like, Ct),
                    $"shapes, {combination}, prefix {like ?? "null"}");
        }

        foreach (var customer in customerValues)
        foreach (var instant in instants)
            await SameRows(() => KeyOrderSearches.NestedAsync(session, customer, instant, Ct),
                () => KeyOrderSearches.NestedAsWrittenAsync(session, customer, instant, Ct),
                $"nested, customer {customer ?? "null"}, shipped after {instant?.ToString("O") ?? "null"}");

        compared.Should().Be(9 * 2 + 9 * 3 + 6);
        nonEmpty.Should().BeGreaterThan(compared / 3, "most combinations select rows, so the comparison is not of empty lists");
    }

    [Fact]
    public async Task AListener_SeesTheQueryVariantItRuns_WithItsParametersNamed() {
        SkipUnlessAvailable();
        var customer = Customer();
        await StoreAsync(customer);
        var listener = new Listener(customer);

        await using var session = NewSession();
        using (SqlCommandListeners.Add(listener))
            await KeyOrderSearches.FlatAsync(session, customer, null, Ct);

        listener.Text.Should().Contain("WHERE (customer = @customer) AND (TRUE)");
        listener.Names.Select(name => name.TrimStart('@')).Should().Equal("customer");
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
