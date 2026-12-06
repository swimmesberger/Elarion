using AwesomeAssertions;
using Elarion.Sql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The values a hand-written statement binds for the mapped types of spec 0017: the conversions the assembly's
/// generated module initializer registered, applied to single values, <c>IN</c> lists and arrays.
/// </summary>
public sealed class SqlValueConversionsTests {
    private enum UnmappedColor {
        Red
    }

    [Fact]
    public void TypedId_BindsItsProviderValue() {
        var id = TypedOrderId.New();

        var sql = new SqlStatement($"SELECT * FROM typed_orders WHERE id = {id}");

        sql.ParameterValues.Should().Equal(id.Value);
    }

    [Fact]
    public void AssemblyConverter_BindsItsProviderValue_AndNullStaysNull() {
        var code = new CustomerCode("C-1");
        CustomerCode? none = null;

        var sql = new SqlStatement($"SELECT * FROM typed_orders WHERE customer = {code} OR referred_by = {none}");

        sql.ParameterValues.Should().Equal(new object?[] { "C-1", null });
    }

    [Fact]
    public void Enums_BindByTheirTypesRule() {
        TypedOrderStatus? previous = TypedOrderStatus.Canceled;

        var sql = new SqlStatement(
            $"SELECT {TypedOrderStatus.Shipped}, {previous}, {TypedOrderFlags.Gift | TypedOrderFlags.Express}, {TypedPriority.High}, {TypedChannel.Phone}");

        sql.ParameterValues.Should().Equal("Shipped", "Cancelled", 3, 2, "Phone");
    }

    [Fact]
    public void EnumValueWithoutAName_ThrowsWhenStoredAsText() {
        var act = () => new SqlStatement($"SELECT {(TypedOrderStatus)42}");

        act.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*no name*TypedOrderStatus*");
    }

    [Fact]
    public void UnregisteredEnum_Throws() {
        UnmappedColor? nullable = UnmappedColor.Red;

        var direct = () => new SqlStatement($"SELECT {UnmappedColor.Red}");
        var boxed = () => new SqlStatement($"SELECT {nullable}");

        direct.Should().Throw<NotSupportedException>().WithMessage("*UnmappedColor*[SqlEnum]*");
        boxed.Should().Throw<NotSupportedException>().WithMessage("*UnmappedColor*");
    }

    [Fact]
    public void Instant_BindsAsUtc() {
        var local = new DateTimeOffset(2026, 7, 1, 10, 0, 0, TimeSpan.FromHours(2));
        DateTimeOffset? nullable = local;

        var sql = new SqlStatement($"SELECT {local}, {nullable}");

        sql.ParameterValues.Should().AllBeEquivalentTo(new DateTimeOffset(2026, 7, 1, 8, 0, 0, TimeSpan.Zero));
        sql.ParameterValues.Cast<DateTimeOffset>().Select(static value => value.Offset)
            .Should().AllBeEquivalentTo(TimeSpan.Zero);
    }

    [Fact]
    public void InList_ConvertsEveryItem() {
        var first = TypedOrderId.New();
        var second = TypedOrderId.New();
        List<TypedOrderStatus> statuses = [TypedOrderStatus.Open, TypedOrderStatus.Cancelled];

        var sql = new SqlStatement(
            $"SELECT * FROM typed_orders WHERE id IN {new[] { first, second }} AND status IN {statuses}");

        sql.Text.Should().Be("SELECT * FROM typed_orders WHERE id IN (@p0, @p1) AND status IN (@p2, @p3)");
        sql.ParameterValues.Should().Equal(first.Value, second.Value, "Open", "Cancelled");
    }

    [Fact]
    public void Array_ConvertsEveryElement_AndPlainArraysAreBoundAsGiven() {
        var id = TypedOrderId.New();
        int[] plain = [1, 2];

        var sql = new SqlStatement(
            $"SELECT {SqlArray.Of(new[] { id })}, {SqlArray.Of(new List<CustomerCode> { new("C-1") })}, {SqlArray.Of(plain)}");

        sql.ParameterValues[0].Should().BeOfType<Guid[]>().Which.Should().Equal(id.Value);
        sql.ParameterValues[1].Should().BeOfType<string[]>().Which.Should().Equal("C-1");
        sql.ParameterValues[2].Should().BeSameAs(plain);
    }
}
