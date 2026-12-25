using AwesomeAssertions;
using Elarion.Sql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The acceptance scenarios of spec 0047 that run: a declared query answers what its statement returns, a single value,
/// a plain row type, the rows changed or nothing, on every supported database by a derived class.
/// </summary>
public abstract partial class SqlDeclaredQueryTests {
    private async Task<KeyOrder> StoreShippedAsync(string customer, DateTimeOffset shippedAt) {
        await using var session = NewSession();
        return await session.InsertAsync(new KeyOrder {
            Id = Guid.CreateVersion7(), Customer = customer, Status = KeyOrderStatus.Shipped, ShippedAt = shippedAt
        }, Ct);
    }

    [Fact]
    public async Task AValueQuery_AnswersTheValueSelected() {
        SkipUnlessAvailable();
        var customer = Customer();
        await StoreAsync(customer);
        await StoreAsync(customer);

        await using var session = NewSession();
        (await session.RunAsync(KeyOrderAnswers.LettersOf(customer), Ct)).Should().Be(2 * customer.Length);
        (await session.RunAsync(KeyOrderAnswers.CountOf(customer), Ct)).Should().Be(2);
        (await session.RunAsync(KeyOrderAnswers.AnyOf(customer), Ct)).Should().BeTrue();
        (await session.RunAsync(KeyOrderAnswers.AnyOf(Customer()), Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task ANullableValue_IsNullForNull_AndANonNullableOneThrows() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var nobody = Customer();

        (await session.RunAsync(KeyOrderAnswers.MaxVersion(nobody), Ct)).Should().BeNull();
        var read = () => session.RunAsync(KeyOrderAnswers.MaxVersionOrThrow(nobody), Ct);
        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*is NULL*");
    }

    [Fact]
    public async Task AValueQuery_ReadsAValueAsARecordReadsItsProperty() {
        SkipUnlessAvailable();
        var shippedAt = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.FromHours(1));
        var stored = await StoreShippedAsync(Customer(), shippedAt);

        await using var session = NewSession();
        var record = await session.RunAsync(KeyOrderAnswers.Get(stored.Id), Ct);
        (await session.RunAsync(KeyOrderAnswers.StatusOf(stored.Id), Ct)).Should().Be(KeyOrderStatus.Shipped);
        (await session.RunAsync(KeyOrderAnswers.ShippedAt(stored.Id), Ct)).Should().Be(record.ShippedAt);
        (await session.RunAsync(KeyOrderAnswers.ShippedAt(stored.Id), Ct))!.Value.Should().Be(shippedAt);
    }

    [Fact]
    public async Task AOneValueQuery_AnswersNullForNoRow_WhenNullable_AndThrowsForTwoRows() {
        SkipUnlessAvailable();
        var customer = Customer();
        var stored = await StoreAsync(customer);
        await StoreAsync(customer);

        await using var session = NewSession();
        (await session.RunAsync(KeyOrderAnswers.CustomerOf(stored.Id), Ct)).Should().Be(customer);
        (await session.RunAsync(KeyOrderAnswers.CustomerOf(Guid.CreateVersion7()), Ct)).Should().BeNull();

        var two = () => session.RunAsync(KeyOrderAnswers.OnlyCustomer(customer), Ct);
        await two.Should().ThrowAsync<InvalidOperationException>().WithMessage("*more than one row*");
        var none = () => session.RunAsync(KeyOrderAnswers.OnlyCustomer(Customer()), Ct);
        await none.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no row*");
    }

    [Fact]
    public async Task AValueQueryOverTwoColumns_Throws_BeforeAnyRow() {
        SkipUnlessAvailable();
        var stored = await StoreAsync(Customer());

        await using var session = NewSession();
        var read = () => session.RunAsync(KeyOrderAnswers.TwoColumns(stored.Id), Ct);

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*2 columns*");
    }

    [Fact]
    public async Task AListOfValues_AnswersEveryRowsValue_InOrder() {
        SkipUnlessAvailable();
        var customer = Customer();
        var first = await StoreAsync(customer);
        var shippedAt = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var second = await StoreShippedAsync(customer, shippedAt);

        await using var session = NewSession();
        var ids = await session.RunAsync(KeyOrderAnswers.IdsOf(customer), Ct);
        ids.Should().Equal(new[] { first.Id, second.Id }.OrderBy(id => id.ToString(), StringComparer.Ordinal));

        // NULL reads as null for a nullable element.
        var shipped = await session.RunAsync(KeyOrderAnswers.ShippedOf(customer), Ct);
        shipped.Should().HaveCount(2).And.Contain((DateTimeOffset?)null);
        shipped.Should().Contain(value => value == shippedAt);
    }

    [Fact]
    public async Task AnIntOverAStatementThatChangesRows_AnswersTheRowsChanged_AndOverRETURNING_TheValueReturned() {
        SkipUnlessAvailable();
        var customer = Customer();
        var stored = await StoreAsync(customer);
        await StoreAsync(customer);

        await using var session = NewSession();
        (await session.RunAsync(KeyOrderAnswers.Touch(customer), Ct)).Should().Be(2);
        (await session.RunAsync(KeyOrderAnswers.TouchReturningVersion(stored.Id), Ct)).Should().Be(stored.Version);
        (await session.RunAsync(KeyOrderAnswers.TouchReturningRows(customer), Ct)).Should().HaveCount(2)
            .And.Contain(stored);
    }

    [Fact]
    public async Task AQueryWithoutAResult_RunsTheStatement() {
        SkipUnlessAvailable();
        var customer = Customer();
        await StoreAsync(customer);

        await using var session = NewSession();
        await session.RunAsync(KeyOrderAnswers.DeleteOf(customer), Ct);

        (await session.RunAsync(KeyOrderAnswers.CountOf(customer), Ct)).Should().Be(0);
    }

    [Fact]
    public async Task ARecordAnsweredAsT_ThrowsForNoRow() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var read = () => session.RunAsync(KeyOrderAnswers.Get(Guid.CreateVersion7()), Ct);

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no row*");
    }

    [Fact]
    public async Task APlainRowType_IsReadThroughItsConstructor_EachColumnByItsName() {
        SkipUnlessAvailable();
        var customer = Customer();
        var shippedAt = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
        var open = await StoreAsync(customer);
        var shipped = await StoreShippedAsync(customer, shippedAt);

        await using var session = NewSession();
        var rows = await session.RunAsync(KeyOrderAnswers.SummariesOf(customer), Ct);

        rows.Should().BeEquivalentTo([
            new KeyOrderSummary(open.Id, customer, KeyOrderStatus.Open, null),
            new KeyOrderSummary(shipped.Id, customer, KeyOrderStatus.Shipped, (await session.RunAsync(KeyOrderAnswers.Get(shipped.Id), Ct)).ShippedAt)
        ]);
    }

    [Fact]
    public async Task APlainRowType_IsReadThroughItsInitializer_OrNullForNoRow_OrThrowsWhenNotNullable() {
        SkipUnlessAvailable();
        var customer = Customer();
        var stored = await StoreAsync(customer);

        await using var session = NewSession();
        var line = await session.RunAsync(KeyOrderAnswers.Line(stored.Id), Ct);
        line.Should().NotBeNull();
        line!.Id.Should().Be(stored.Id);
        line.OrderedBy.Should().Be(customer);

        (await session.RunAsync(KeyOrderAnswers.Line(Guid.CreateVersion7()), Ct)).Should().BeNull();
        var read = () => session.RunAsync(KeyOrderAnswers.LineOrThrow(Guid.CreateVersion7()), Ct);
        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no row*");
    }

    [Fact]
    public async Task APlainRowType_WithoutAMembersColumn_OrWithAColumnOfNoMember_Throws() {
        SkipUnlessAvailable();
        var customer = Customer();
        await StoreAsync(customer);

        await using var session = NewSession();
        var missing = () => session.RunAsync(KeyOrderAnswers.SummariesWithoutShippedAt(customer), Ct);
        await missing.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no column 'shipped_at'*ShippedAt*");

        var extra = () => session.RunAsync(KeyOrderAnswers.SummariesWithVersion(customer), Ct);
        await extra.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'version' is read into no member*");
    }

    [Fact]
    public async Task EveryQueryVariant_OfASingleValue_AnswersAsTheSqlAsWritten() {
        SkipUnlessAvailable();
        var customer = Customer();
        await StoreAsync(customer);
        await StoreAsync(customer, KeyOrderStatus.Shipped);

        await using var session = NewSession();
        foreach (var who in new[] { null, customer, Customer() })
        foreach (var status in new KeyOrderStatus?[] { null, KeyOrderStatus.Open, KeyOrderStatus.Shipped })
            (await session.RunAsync(KeyOrderAnswers.CountWhere(who, status), Ct)).Should()
                .Be(await session.RunAsync(KeyOrderAnswers.CountWhereAsWritten(who, status), Ct), $"customer {who ?? "null"}, status {status}");

        (await session.RunAsync(KeyOrderAnswers.CountWhere(customer, null), Ct)).Should().Be(2);
    }

    [Fact]
    public async Task AValueOfAConvertedType_IsReadThroughItsConverter_AndFromRETURNING() {
        SkipUnlessAvailable();
        var customer = Customer();
        var id = Guid.CreateVersion7();

        await using var session = NewSession();
        (await session.RunAsync(KeyOrderAnswers.Create(id, customer), Ct)).Should().Be(new TypedOrderId(id));
        (await session.RunAsync(KeyOrderAnswers.TypedId(id), Ct)).Should().Be(new TypedOrderId(id));
        (await session.RunAsync(KeyOrderAnswers.TypedId(Guid.CreateVersion7()), Ct)).Should().BeNull();
    }

    [Fact]
    public async Task ADate_IsReadAsDateOnly() {
        SkipUnlessAvailable();
        await using var session = NewSession();

        (await session.RunAsync(KeyOrderAnswers.Day(new DateOnly(2026, 3, 1)), Ct)).Should().Be(new DateOnly(2026, 3, 1));
    }

    [Fact]
    public async Task AStructPlainRowType_AnsweredAsNullable_IsTheRow_OrNull() {
        SkipUnlessAvailable();
        var customer = Customer();
        await StoreAsync(customer);
        await StoreAsync(customer);

        await using var session = NewSession();
        (await session.RunAsync(KeyOrderAnswers.CountRow(customer), Ct)).Should().Be(new KeyOrderCount(customer, 2));
        (await session.RunAsync(KeyOrderAnswers.CountRow(Customer()), Ct)).Should().BeNull();
    }

    [Fact]
    public async Task EveryQueryVariant_OfAPlainRowType_ReadsTheRows() {
        SkipUnlessAvailable();
        var customer = Customer();
        var open = await StoreAsync(customer);
        var shipped = await StoreAsync(customer, KeyOrderStatus.Shipped);

        await using var session = NewSession();
        (await session.RunAsync(KeyOrderAnswers.SummariesWhere(customer, null), Ct)).Select(row => row.Id)
            .Should().BeEquivalentTo([open.Id, shipped.Id]);
        (await session.RunAsync(KeyOrderAnswers.SummariesWhere(customer, KeyOrderStatus.Shipped), Ct)).Should()
            .Equal(new KeyOrderSummary(shipped.Id, customer, KeyOrderStatus.Shipped, null));
    }
}
