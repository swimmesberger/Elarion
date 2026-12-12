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
        (await KeyOrderAnswers.LettersOfAsync(session, customer, Ct)).Should().Be(2 * customer.Length);
        (await KeyOrderAnswers.CountOfAsync(session, customer, Ct)).Should().Be(2);
        (await KeyOrderAnswers.AnyOfAsync(session, customer, Ct)).Should().BeTrue();
        (await KeyOrderAnswers.AnyOfAsync(session, Customer(), Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task ANullableValue_IsNullForNull_AndANonNullableOneThrows() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var nobody = Customer();

        (await KeyOrderAnswers.MaxVersionAsync(session, nobody, Ct)).Should().BeNull();
        var read = () => KeyOrderAnswers.MaxVersionOrThrowAsync(session, nobody, Ct);
        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*is NULL*");
    }

    [Fact]
    public async Task AValueQuery_ReadsAValueAsARecordReadsItsProperty() {
        SkipUnlessAvailable();
        var shippedAt = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.FromHours(1));
        var stored = await StoreShippedAsync(Customer(), shippedAt);

        await using var session = NewSession();
        var record = await KeyOrderAnswers.GetAsync(session, stored.Id, Ct);
        (await KeyOrderAnswers.StatusOfAsync(session, stored.Id, Ct)).Should().Be(KeyOrderStatus.Shipped);
        (await KeyOrderAnswers.ShippedAtAsync(session, stored.Id, Ct)).Should().Be(record.ShippedAt);
        (await KeyOrderAnswers.ShippedAtAsync(session, stored.Id, Ct))!.Value.Should().Be(shippedAt);
    }

    [Fact]
    public async Task AOneValueQuery_AnswersNullForNoRow_WhenNullable_AndThrowsForTwoRows() {
        SkipUnlessAvailable();
        var customer = Customer();
        var stored = await StoreAsync(customer);
        await StoreAsync(customer);

        await using var session = NewSession();
        (await KeyOrderAnswers.CustomerOfAsync(session, stored.Id, Ct)).Should().Be(customer);
        (await KeyOrderAnswers.CustomerOfAsync(session, Guid.CreateVersion7(), Ct)).Should().BeNull();

        var two = () => KeyOrderAnswers.OnlyCustomerAsync(session, customer, Ct);
        await two.Should().ThrowAsync<InvalidOperationException>().WithMessage("*more than one row*");
        var none = () => KeyOrderAnswers.OnlyCustomerAsync(session, Customer(), Ct);
        await none.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no row*");
    }

    [Fact]
    public async Task AValueQueryOverTwoColumns_Throws_BeforeAnyRow() {
        SkipUnlessAvailable();
        var stored = await StoreAsync(Customer());

        await using var session = NewSession();
        var read = () => KeyOrderAnswers.TwoColumnsAsync(session, stored.Id, Ct);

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
        var ids = await KeyOrderAnswers.IdsOfAsync(session, customer, Ct);
        ids.Should().Equal(new[] { first.Id, second.Id }.OrderBy(id => id.ToString(), StringComparer.Ordinal));

        // NULL reads as null for a nullable element.
        var shipped = await KeyOrderAnswers.ShippedOfAsync(session, customer, Ct);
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
        (await KeyOrderAnswers.TouchAsync(session, customer, Ct)).Should().Be(2);
        (await KeyOrderAnswers.TouchReturningVersionAsync(session, stored.Id, Ct)).Should().Be(stored.Version);
        (await KeyOrderAnswers.TouchReturningRowsAsync(session, customer, Ct)).Should().HaveCount(2)
            .And.Contain(stored);
    }

    [Fact]
    public async Task AQueryWithoutAResult_RunsTheStatement() {
        SkipUnlessAvailable();
        var customer = Customer();
        await StoreAsync(customer);

        await using var session = NewSession();
        await KeyOrderAnswers.DeleteOfAsync(session, customer, Ct);

        (await KeyOrderAnswers.CountOfAsync(session, customer, Ct)).Should().Be(0);
    }

    [Fact]
    public async Task ARecordAnsweredAsT_ThrowsForNoRow() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var read = () => KeyOrderAnswers.GetAsync(session, Guid.CreateVersion7(), Ct);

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
        var rows = await KeyOrderAnswers.SummariesOfAsync(session, customer, Ct);

        rows.Should().BeEquivalentTo([
            new KeyOrderSummary(open.Id, customer, KeyOrderStatus.Open, null),
            new KeyOrderSummary(shipped.Id, customer, KeyOrderStatus.Shipped, (await KeyOrderAnswers.GetAsync(session, shipped.Id, Ct)).ShippedAt)
        ]);
    }

    [Fact]
    public async Task APlainRowType_IsReadThroughItsInitializer_OrNullForNoRow_OrThrowsWhenNotNullable() {
        SkipUnlessAvailable();
        var customer = Customer();
        var stored = await StoreAsync(customer);

        await using var session = NewSession();
        var line = await KeyOrderAnswers.LineAsync(session, stored.Id, Ct);
        line.Should().NotBeNull();
        line!.Id.Should().Be(stored.Id);
        line.OrderedBy.Should().Be(customer);

        (await KeyOrderAnswers.LineAsync(session, Guid.CreateVersion7(), Ct)).Should().BeNull();
        var read = () => KeyOrderAnswers.LineOrThrowAsync(session, Guid.CreateVersion7(), Ct);
        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no row*");
    }

    [Fact]
    public async Task APlainRowType_WithoutAMembersColumn_OrWithAColumnOfNoMember_Throws() {
        SkipUnlessAvailable();
        var customer = Customer();
        await StoreAsync(customer);

        await using var session = NewSession();
        var missing = () => KeyOrderAnswers.SummariesWithoutShippedAtAsync(session, customer, Ct);
        await missing.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no column 'shipped_at'*ShippedAt*");

        var extra = () => KeyOrderAnswers.SummariesWithVersionAsync(session, customer, Ct);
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
            (await KeyOrderAnswers.CountWhereAsync(session, who, status, Ct)).Should()
                .Be(await KeyOrderAnswers.CountWhereAsWrittenAsync(session, who, status, Ct), $"customer {who ?? "null"}, status {status}");

        (await KeyOrderAnswers.CountWhereAsync(session, customer, null, Ct)).Should().Be(2);
    }

    [Fact]
    public async Task AValueOfAConvertedType_IsReadThroughItsConverter_AndFromRETURNING() {
        SkipUnlessAvailable();
        var customer = Customer();
        var id = Guid.CreateVersion7();

        await using var session = NewSession();
        (await KeyOrderAnswers.CreateAsync(session, id, customer, Ct)).Should().Be(new TypedOrderId(id));
        (await KeyOrderAnswers.TypedIdAsync(session, id, Ct)).Should().Be(new TypedOrderId(id));
        (await KeyOrderAnswers.TypedIdAsync(session, Guid.CreateVersion7(), Ct)).Should().BeNull();
    }

    [Fact]
    public async Task ADate_IsReadAsDateOnly() {
        SkipUnlessAvailable();
        await using var session = NewSession();

        (await KeyOrderAnswers.DayAsync(session, new DateOnly(2026, 3, 1), Ct)).Should().Be(new DateOnly(2026, 3, 1));
    }

    [Fact]
    public async Task AStructPlainRowType_AnsweredAsNullable_IsTheRow_OrNull() {
        SkipUnlessAvailable();
        var customer = Customer();
        await StoreAsync(customer);
        await StoreAsync(customer);

        await using var session = NewSession();
        (await KeyOrderAnswers.CountRowAsync(session, customer, Ct)).Should().Be(new KeyOrderCount(customer, 2));
        (await KeyOrderAnswers.CountRowAsync(session, Customer(), Ct)).Should().BeNull();
    }

    [Fact]
    public async Task EveryQueryVariant_OfAPlainRowType_ReadsTheRows() {
        SkipUnlessAvailable();
        var customer = Customer();
        var open = await StoreAsync(customer);
        var shipped = await StoreAsync(customer, KeyOrderStatus.Shipped);

        await using var session = NewSession();
        (await KeyOrderAnswers.SummariesWhereAsync(session, customer, null, Ct)).Select(row => row.Id)
            .Should().BeEquivalentTo([open.Id, shipped.Id]);
        (await KeyOrderAnswers.SummariesWhereAsync(session, customer, KeyOrderStatus.Shipped, Ct)).Should()
            .Equal(new KeyOrderSummary(shipped.Id, customer, KeyOrderStatus.Shipped, null));
    }
}
