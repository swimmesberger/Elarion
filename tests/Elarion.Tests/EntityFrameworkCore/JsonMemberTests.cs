using AwesomeAssertions;
using Elarion.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Elarion.Tests.EntityFrameworkCore;

/// <summary>
/// The in-memory meaning of <see cref="JsonMember"/> (spec 0087, FR-014 to FR-016 and FR-018): the method bodies a rule
/// applied to objects and a unit test without a database run. <see cref="JsonMemberPostgreSqlTests"/> runs the same
/// inputs through PostgreSQL and compares.
/// </summary>
public sealed class JsonMemberTests {
    private const string Canonical = """{"a":"12.50","d":"2026-03-01","b":"true","t":"Wien"}""";

    [Fact]
    public void CanonicalTexts_ReadAsANumberADateABooleanAndText() {
        JsonMember.Number(Canonical, "a").Should().Be(12.50m);
        JsonMember.Date(Canonical, "d").Should().Be(new DateOnly(2026, 3, 1));
        JsonMember.Boolean(Canonical, "b").Should().BeTrue();
        JsonMember.Text(Canonical, "t").Should().Be("Wien");
    }

    [Fact]
    public void NativeNumberAndBoolean_ReadAsValuesAndAsTheirText() {
        const string json = """{"n":12.5,"b":true}""";

        JsonMember.Number(json, "n").Should().Be(12.5m);
        JsonMember.Boolean(json, "b").Should().BeTrue();
        JsonMember.Text(json, "n").Should().Be("12.5");
        JsonMember.Text(json, "b").Should().Be("true");
    }

    [Theory]
    [InlineData(null, "a")] // a NULL column
    [InlineData("[1,2]", "a")] // not an object
    [InlineData("\"a\"", "a")] // not an object
    [InlineData("5", "a")] // not an object
    [InlineData("null", "a")] // the column holds JSON null
    [InlineData("""{"b":"1"}""", "a")] // no such member
    [InlineData("""{"a":null}""", "a")] // the member is JSON null
    [InlineData("not json", "a")]
    [InlineData("", "a")]
    [InlineData("""{"a":"1",}""", "a")] // a trailing comma is no JSON
    [InlineData("""{"a":"1"}""", null)] // no member name: the SQL reads a NULL parameter as nothing too
    public void NoValueNoObjectNoMemberOrJsonNull_ReadsAsNullWithEachMethod(string? json, string? member) {
        JsonMember.Text(json, member!).Should().BeNull();
        JsonMember.Number(json, member!).Should().BeNull();
        JsonMember.Date(json, member!).Should().BeNull();
        JsonMember.Boolean(json, member!).Should().BeNull();
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("1e5")]
    [InlineData("12,5")]
    [InlineData("2026-13-45")]
    [InlineData("yes")]
    [InlineData("")]
    public void MalformedValues_ReadAsNullAsANumberADateAndABoolean(string value) {
        var json = $$"""{"a":"{{value}}"}""";

        JsonMember.Number(json, "a").Should().BeNull();
        JsonMember.Date(json, "a").Should().BeNull();
        JsonMember.Boolean(json, "a").Should().BeNull();
        JsonMember.Text(json, "a").Should().Be(value);
    }

    [Fact]
    public void OrderByNumberWithRowsWithoutAValueLast_IsTheSameInBothDirections() {
        var rows = new[] { Row(1, """{"a":"10"}"""), Row(2, null), Row(3, """{"a":2}"""), Row(4, """{"a":"x"}""") }
            .AsQueryable();

        rows.OrderBy(row => JsonMember.Number(row.Json, "a") == null)
            .ThenBy(row => JsonMember.Number(row.Json, "a"))
            .ThenBy(row => row.Position)
            .Select(row => row.Position)
            .Should().Equal(3, 1, 2, 4);
        rows.OrderBy(row => JsonMember.Number(row.Json, "a") == null)
            .ThenByDescending(row => JsonMember.Number(row.Json, "a"))
            .ThenBy(row => row.Position)
            .Select(row => row.Position)
            .Should().Equal(1, 3, 2, 4);
    }

    [Fact]
    public void FilterByNumberAtLeastFive_ReturnsTheRowWithTen() {
        var rows = new[] { Row(1, """{"a":"2"}"""), Row(2, """{"a":10}"""), Row(3, "{}") }.AsQueryable();

        rows.Where(row => JsonMember.Number(row.Json, "a") >= 5).Select(row => row.Position).Should().Equal(2);
    }

    [Fact]
    public void FilterByADateRange_ReturnsTheRowsInsideIt() {
        var rows = new[] {
            Row(1, """{"d":"2025-12-31"}"""), Row(2, """{"d":"2026-01-01"}"""), Row(3, """{"d":"2026-06-30"}"""),
            Row(4, """{"d":"2026-07-01"}"""), Row(5, """{"d":"2026-02-30"}""")
        }.AsQueryable();
        var from = new DateOnly(2026, 1, 1);
        var to = new DateOnly(2026, 6, 30);

        rows.Where(row => JsonMember.Date(row.Json, "d") >= from && JsonMember.Date(row.Json, "d") <= to)
            .Select(row => row.Position)
            .Should().Equal(2, 3);
    }

    // Parity question 1: a JSON number with an exponent. jsonb stores a number as numeric and prints it without an
    // exponent, the scale of the written fraction less the exponent; the in-memory text is built the same way, and the
    // number reads from that text.
    [Theory]
    [InlineData("1e5", "100000")]
    [InlineData("1E+2", "100")]
    [InlineData("1.50E1", "15.0")]
    [InlineData("123e-5", "0.00123")]
    [InlineData("0.05e1", "0.5")]
    [InlineData("-1.5e2", "-150")]
    [InlineData("-0", "0")]
    [InlineData("-0.0", "0.0")]
    [InlineData("-0e3", "0")]
    [InlineData("12.50", "12.50")]
    public void NumberWithAnExponent_ReadsAsItsValueAndItsTextHasNoExponent(string number, string text) {
        var json = $$"""{"a":{{number}}}""";

        JsonMember.Text(json, "a").Should().Be(text);
        JsonMember.Number(json, "a").Should().Be(decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture));
    }

    // Parity question 2: a number beyond decimal. PostgreSQL's numeric holds it, but reading it into a decimal
    // overflows, so both sides read a number of at most 28 digits, which a decimal always holds exactly.
    [Theory]
    [InlineData("\"9999999999999999999999999999\"", "9999999999999999999999999999")]
    [InlineData("\"-0.123456789012345678901234567\"", "-0.123456789012345678901234567")]
    [InlineData("\"0.000000000000000000000000001\"", "0.000000000000000000000000001")]
    [InlineData("1e27", "1000000000000000000000000000")]
    [InlineData("1e-26", "0.00000000000000000000000001")]
    public void NumberOfTwentyEightDigits_ReadsExactly(string value, string expected) {
        var json = $$"""{"a":{{value}}}""";

        JsonMember.Number(json, "a").Should().Be(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("\"12345678901234567890123456789\"")] // 29 digits
    [InlineData("\"0.1234567890123456789012345678\"")] // 29 digits, the zero before the point counted
    [InlineData("\"0000000000000000000000000000001\"")]
    [InlineData("1e28")]
    [InlineData("1e-28")]
    [InlineData("1e400")]
    [InlineData("79228162514264337593543950336")]
    public void NumberOfMoreThanTwentyEightDigits_ReadsAsNull(string value) {
        JsonMember.Number($$"""{"a":{{value}}}""", "a").Should().BeNull();
    }

    [Fact]
    public void NumberBeyondWhatPostgreSqlStores_ReadsAsNoValue() {
        JsonMember.Text("""{"a":1e200000}""", "a").Should().BeNull();
        JsonMember.Text("""{"a":1e-20000}""", "a").Should().BeNull();
        JsonMember.Text("""{"a":1e99999999999}""", "a").Should().BeNull();
    }

    // Parity question 3: Text of an object or an array. jsonb_extract_path_text prints the member's JSON in jsonb's own
    // layout, which the in-memory text cannot reproduce; the translation tests the member's type, so both answer null.
    [Theory]
    [InlineData("""{"a":{"b":1}}""")]
    [InlineData("""{"a":[1,2]}""")]
    [InlineData("""{"a":[]}""")]
    public void TextOfAnObjectOrAnArray_ReadsAsNull(string json) {
        JsonMember.Text(json, "a").Should().BeNull();
        JsonMember.Number(json, "a").Should().BeNull();
        JsonMember.Boolean(json, "a").Should().BeNull();
    }

    [Fact]
    public void ArrayColumnAndAMemberNamedLikeAnIndex_ReadsAsNull() {
        JsonMember.Text("""["x","y"]""", "0").Should().BeNull();
        JsonMember.Number("[10,20]", "0").Should().BeNull();
    }

    [Fact]
    public void RepeatedMember_ReadsTheLastAsJsonbKeepsIt() {
        JsonMember.Number("""{"a":"1","a":"2"}""", "a").Should().Be(2m);
    }

    [Fact]
    public void MemberName_IsComparedByOrdinal() {
        JsonMember.Text("""{"City":"Wien"}""", "city").Should().BeNull();
        JsonMember.Text("""{"City":"Wien"}""", "City").Should().Be("Wien");
    }

    [Theory]
    [InlineData("\"+5\"", "5")]
    [InlineData("\"-0.50\"", "-0.50")]
    [InlineData("\"007\"", "7")]
    public void NumberText_WithASignAFractionOrLeadingZeros_Reads(string value, string expected) {
        JsonMember.Number($$"""{"a":{{value}}}""", "a").Should().Be(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("\"5.\"")]
    [InlineData("\".5\"")]
    [InlineData("\" 5\"")]
    [InlineData("\"12\\n\"")] // a final line feed, which .NET's `$` would accept
    [InlineData("\"١٢\"")] // Arabic-Indic digits, which .NET's \d would accept
    [InlineData("\"5e2\"")]
    [InlineData("\"0x10\"")]
    [InlineData("\"NaN\"")]
    [InlineData("\"Infinity\"")]
    public void NumberText_OutsideTheGrammar_ReadsAsNull(string value) {
        JsonMember.Number($$"""{"a":{{value}}}""", "a").Should().BeNull();
    }

    [Theory]
    [InlineData("2024-02-29", true)]
    [InlineData("0001-01-01", true)]
    [InlineData("9999-12-31", true)]
    [InlineData("2026-02-29", false)]
    [InlineData("0000-01-01", false)]
    [InlineData("2026-3-01", false)]
    [InlineData(" 2026-03-01", false)]
    [InlineData("2026-03-01T00:00", false)]
    [InlineData("20260301", false)]
    [InlineData("2026-03-01\\n", false)]
    public void DateText_ReadsOnlyAsACalendarDateInIsoForm(string value, bool reads) {
        var date = JsonMember.Date($$"""{"a":"{{value}}"}""", "a");

        if (reads) date.Should().Be(DateOnly.ParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        else date.Should().BeNull();
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("\"false\"", false)]
    [InlineData("\"True\"", null)]
    [InlineData("\"TRUE\"", null)]
    [InlineData("1", null)]
    [InlineData("\"1\"", null)]
    [InlineData("\" true\"", null)]
    public void Boolean_ReadsOnlyTrueOrFalse(string value, bool? expected) {
        JsonMember.Boolean($$"""{"a":{{value}}}""", "a").Should().Be(expected);
    }

    [Fact]
    public void TextThatIsNotValidUtf16_OrEscapesAnUnpairedSurrogate_ReadsAsNull() {
        JsonMember.Text("{\"a\":\"\ud800\"}", "a").Should().BeNull();
        JsonMember.Text("""{"a":"\ud800"}""", "a").Should().BeNull();
    }

    [Fact]
    public void DeeplyNestedDocument_IsRead() {
        var json = """{"a":"1","x":""" + new string('[', 5000) + new string(']', 5000) + "}";

        JsonMember.Number(json, "a").Should().Be(1m);
    }

    [Fact]
    public async Task SqliteContextWithTheOptionsCall_OrderingByAJsonMember_ThrowsNamingTheProvider() {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var context = new JsonMemberSqliteContext(new DbContextOptionsBuilder<JsonMemberSqliteContext>()
            .UseSqlite(connection)
            .UseElarionJsonMembers()
            .Options);
        await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var read = () => context.Rows.OrderBy(row => JsonMember.Number(row.Json, "a"))
            .ToListAsync(TestContext.Current.CancellationToken);

        var thrown = await read.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain("Microsoft.EntityFrameworkCore.Sqlite")
            .And.Contain("JsonMember.Number needs PostgreSQL");
    }

    [Theory]
    [InlineData("json")]
    [InlineData("text")]
    public void PostgreSqlColumnThatIsNotJsonb_ReadingItWithAJsonMember_ThrowsNamingTheColumnType(string columnType) {
        // Translating a query opens no connection, so this needs no database. EF Core keeps one model per context type
        // and service provider, so each column type gets a provider of its own.
        using var context = new JsonMemberOtherColumnContext(columnType,
            new DbContextOptionsBuilder<JsonMemberOtherColumnContext>()
                .UseNpgsql("Host=localhost;Database=none")
                .UseElarionJsonMembers()
                .EnableServiceProviderCaching(false)
                .Options);

        var read = () => context.Rows.OrderBy(row => JsonMember.Text(row.Json, "a")).ToQueryString();

        read.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain($"'{columnType}'").And.Contain("HasColumnType(\"jsonb\")");
    }

    private static JsonMemberRow Row(int position, string? json) {
        return new JsonMemberRow { Id = Guid.CreateVersion7(), Group = "memory", Position = position, Json = json };
    }

    private sealed class JsonMemberSqliteContext(DbContextOptions<JsonMemberSqliteContext> options) : DbContext(options) {
        public DbSet<JsonMemberRow> Rows => Set<JsonMemberRow>();
    }

    private sealed class JsonMemberOtherColumnContext(
        string columnType, DbContextOptions<JsonMemberOtherColumnContext> options) : DbContext(options) {
        public DbSet<JsonMemberRow> Rows => Set<JsonMemberRow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) {
            modelBuilder.Entity<JsonMemberRow>().Property(row => row.Json).HasColumnType(columnType);
        }
    }
}
