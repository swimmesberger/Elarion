using AwesomeAssertions;
using Elarion.EntityFrameworkCore;
using Elarion.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.EntityFrameworkCore;

/// <summary>
/// <see cref="JsonMember"/> translated for PostgreSQL (spec 0087, FR-015 to FR-017 and FR-019): the scenarios of the
/// stories "A member of a JSON column is read as a typed value" and "A context that was not told fails loudly" against
/// a real database, and a parity test that runs every input through PostgreSQL and through the method bodies.
/// </summary>
[Trait("Category", "Integration")]
public sealed class JsonMemberPostgreSqlTests(JsonMemberPostgreSqlFixture fixture)
    : IClassFixture<JsonMemberPostgreSqlFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CanonicalTexts_ReadAsANumberADateABooleanAndText() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var group = await InsertAsync("""{"a":"12.50","d":"2026-03-01","b":"true","t":"Wien"}""");

        await using var db = fixture.CreateContext();
        var read = await db.Rows.Where(row => row.Group == group)
            .Select(row => new {
                Number = JsonMember.Number(row.Json, "a"),
                Date = JsonMember.Date(row.Json, "d"),
                Boolean = JsonMember.Boolean(row.Json, "b"),
                Text = JsonMember.Text(row.Json, "t")
            })
            .SingleAsync(Ct);

        read.Number.Should().Be(12.50m);
        read.Date.Should().Be(new DateOnly(2026, 3, 1));
        read.Boolean.Should().BeTrue();
        read.Text.Should().Be("Wien");
    }

    [Fact]
    public async Task NativeNumberAndBoolean_ReadAsValuesAndAsTheirText() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var group = await InsertAsync("""{"n":12.5,"b":true}""");
        var number = "n";
        var boolean = "b";

        await using var db = fixture.CreateContext();
        var read = await db.Rows.Where(row => row.Group == group)
            .Select(row => new {
                Number = JsonMember.Number(row.Json, number),
                Boolean = JsonMember.Boolean(row.Json, boolean),
                NumberText = JsonMember.Text(row.Json, number),
                BooleanText = JsonMember.Text(row.Json, boolean)
            })
            .SingleAsync(Ct);

        read.Number.Should().Be(12.5m);
        read.Boolean.Should().BeTrue();
        read.NumberText.Should().Be("12.5");
        read.BooleanText.Should().Be("true");
    }

    [Fact]
    public async Task NoValueNoObjectNoMemberOrJsonNull_ReadsAsNullWithEachMethod() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var group = await InsertAsync(null, "[1,2]", "\"a\"", "5", "null", """{"b":"1"}""", """{"a":null}""");

        await using var db = fixture.CreateContext();
        var reads = await db.Rows.Where(row => row.Group == group)
            .Select(row => new {
                Text = JsonMember.Text(row.Json, "a"),
                Number = JsonMember.Number(row.Json, "a"),
                Date = JsonMember.Date(row.Json, "a"),
                Boolean = JsonMember.Boolean(row.Json, "a")
            })
            .ToListAsync(Ct);

        reads.Should().HaveCount(7).And.AllSatisfy(read => {
            read.Text.Should().BeNull();
            read.Number.Should().BeNull();
            read.Date.Should().BeNull();
            read.Boolean.Should().BeNull();
        });
    }

    [Fact]
    public async Task MalformedValues_ReadAsNullAsANumberADateAndABoolean_AndTheQueryDoesNotFail() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        string[] values = ["abc", "1e5", "12,5", "2026-13-45", "yes", ""];
        var group = await InsertAsync(values.Select(value => $$"""{"a":"{{value}}"}""").ToArray());
        var member = "a";

        await using var db = fixture.CreateContext();
        // Filtered and ordered as well as projected: a cast that raised would fail the whole statement.
        var reads = await db.Rows.Where(row => row.Group == group)
            .Where(row => JsonMember.Number(row.Json, member) == null
                          && JsonMember.Date(row.Json, member) == null
                          && JsonMember.Boolean(row.Json, member) == null)
            .OrderBy(row => JsonMember.Number(row.Json, member))
            .ThenBy(row => JsonMember.Date(row.Json, member))
            .ThenBy(row => row.Position)
            .Select(row => new {
                Number = JsonMember.Number(row.Json, member),
                Date = JsonMember.Date(row.Json, member),
                Boolean = JsonMember.Boolean(row.Json, member),
                Text = JsonMember.Text(row.Json, member)
            })
            .ToListAsync(Ct);

        reads.Select(read => read.Text).Should().Equal(values);
        reads.Should().AllSatisfy(read => {
            read.Number.Should().BeNull();
            read.Date.Should().BeNull();
            read.Boolean.Should().BeNull();
        });
    }

    [Fact]
    public async Task OrderByNumberWithRowsWithoutAValueLast_IsTheSameInBothDirections() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var group = await InsertAsync("""{"a":"10"}""", null, """{"a":2}""", """{"a":"x"}""");
        var key = "a";

        await using var db = fixture.CreateContext();
        var ascending = await db.Rows.Where(row => row.Group == group)
            .OrderBy(row => JsonMember.Number(row.Json, key) == null)
            .ThenBy(row => JsonMember.Number(row.Json, key))
            .ThenBy(row => row.Position)
            .Select(row => row.Position)
            .ToListAsync(Ct);
        var descending = await db.Rows.Where(row => row.Group == group)
            .OrderBy(row => JsonMember.Number(row.Json, key) == null)
            .ThenByDescending(row => JsonMember.Number(row.Json, key))
            .ThenBy(row => row.Position)
            .Select(row => row.Position)
            .ToListAsync(Ct);

        ascending.Should().Equal(2, 0, 1, 3);
        descending.Should().Equal(0, 2, 1, 3);
    }

    [Fact]
    public async Task FilterByNumberAtLeastFive_ReturnsTheRowWithTen() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var group = await InsertAsync("""{"a":"2"}""", """{"a":10}""", "{}", """{"a":"abc"}""");
        var least = 5m;

        await using var db = fixture.CreateContext();
        var positions = await db.Rows.Where(row => row.Group == group)
            .Where(row => JsonMember.Number(row.Json, "a") >= least)
            .Select(row => row.Position)
            .ToListAsync(Ct);

        positions.Should().Equal(1);
    }

    [Fact]
    public async Task FilterByADateRange_ReturnsTheRowsInsideIt() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var group = await InsertAsync(
            """{"d":"2025-12-31"}""", """{"d":"2026-01-01"}""", """{"d":"2026-06-30"}""", """{"d":"2026-07-01"}""",
            """{"d":"2026-02-30"}""", """{"d":"2026-13-45"}""");
        var from = new DateOnly(2026, 1, 1);
        var to = new DateOnly(2026, 6, 30);

        await using var db = fixture.CreateContext();
        var positions = await db.Rows.Where(row => row.Group == group)
            .Where(row => JsonMember.Date(row.Json, "d") >= from && JsonMember.Date(row.Json, "d") <= to)
            .OrderBy(row => row.Position)
            .Select(row => row.Position)
            .ToListAsync(Ct);

        positions.Should().Equal(1, 2);
    }

    [Fact]
    public async Task FilterByTexts_OneOfAListAndAPartOfTheText() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var group = await InsertAsync("""{"t":"Wien"}""", """{"t":"Graz"}""", """{"t":"Linz"}""", """{"t":{"x":1}}""");
        string?[] choices = ["Wien", "Linz"];

        await using var db = fixture.CreateContext();
        var oneOf = await db.Rows.Where(row => row.Group == group)
            .Where(row => choices.Contains(JsonMember.Text(row.Json, "t")))
            .OrderBy(row => row.Position)
            .Select(row => row.Position)
            .ToListAsync(Ct);
        var contains = await db.Rows.Where(row => row.Group == group)
            .Where(row => JsonMember.Text(row.Json, "t")!.Contains("ra"))
            .Select(row => row.Position)
            .ToListAsync(Ct);
        var iLike = await db.Rows.Where(row => row.Group == group)
            .Where(row => EF.Functions.ILike(JsonMember.Text(row.Json, "t")!, "%I%"))
            .OrderBy(row => row.Position)
            .Select(row => row.Position)
            .ToListAsync(Ct);

        oneOf.Should().Equal(0, 2);
        contains.Should().Equal(1);
        iLike.Should().Equal(0, 2);
    }

    [Fact]
    public async Task FilterWrittenOnceOverAnInterface_TranslatesForTheEntity() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var group = await InsertAsync("""{"a":"3"}""", """{"a":"7"}""");

        await using var db = fixture.CreateContext();
        var positions = await AtLeast(db.Rows.Where(row => row.Group == group), "a", 5m)
            .Select(row => row.Position)
            .ToListAsync(Ct);

        positions.Should().Equal(1);
    }

    [Fact]
    public async Task NumberRead_IsTheGuardedCastOverTheMembersText() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var key = "a";

        await using var db = fixture.CreateContext();
        var sql = db.Rows.Select(row => JsonMember.Number(row.Json, key)).ToQueryString();

        sql.ReplaceLineEndings("\n").Should().Be(
            """
            -- @key='a'
            SELECT CASE
                WHEN jsonb_typeof(j."Json") = 'object' AND regexp_like(jsonb_extract_path_text(j."Json", @key), '^[+-]?[0-9]+(\.[0-9]+)?$') AND length(translate(jsonb_extract_path_text(j."Json", @key), '+-.', '')) <= 28 THEN jsonb_extract_path_text(j."Json", @key)::numeric
            END
            FROM json_member_rows AS j
            """);
    }

    [Fact]
    public async Task MemberAsAConstant_IsWrittenAsALiteralOfTheQuery() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        await using var db = fixture.CreateContext();
        var sql = db.Rows.Select(row => JsonMember.Text(row.Json, "it's")).ToQueryString();

        sql.Should().Contain("jsonb_extract_path_text(j.\"Json\", 'it''s')");
    }

    [Fact]
    public async Task MemberAsAParameter_IsBoundNotSpliced() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var group = await InsertAsync("""{"a') OR TRUE --":"1"}""", """{"a":"2"}""");
        var hostile = "a') OR TRUE --";

        await using var db = fixture.CreateContext();
        var reads = await db.Rows.Where(row => row.Group == group)
            .OrderBy(row => row.Position)
            .Select(row => JsonMember.Number(row.Json, hostile))
            .ToListAsync(Ct);

        reads.Should().Equal(1m, null);
    }

    // FR-018: every input of the scenarios, and those of the three parity questions, read alike in PostgreSQL and in
    // memory. The in-memory side reads the text as it was written; PostgreSQL reads what jsonb stored of it.
    [Fact]
    public async Task EveryInput_ReadsInMemoryAsPostgreSqlReadsIt() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var group = await InsertAsync(JsonMemberParityInputs.Documents);

        await using var db = fixture.CreateContext();
        var mismatches = new List<string>();
        foreach (var member in JsonMemberParityInputs.Members) {
            var reads = await db.Rows.Where(row => row.Group == group)
                .OrderBy(row => row.Position)
                .Select(row => new {
                    row.Position,
                    Text = JsonMember.Text(row.Json, member),
                    Number = JsonMember.Number(row.Json, member),
                    Date = JsonMember.Date(row.Json, member),
                    Boolean = JsonMember.Boolean(row.Json, member)
                })
                .ToListAsync(Ct);

            reads.Should().HaveCount(JsonMemberParityInputs.Documents.Length);
            foreach (var read in reads) {
                var json = JsonMemberParityInputs.Documents[read.Position];
                Compare("Text", read.Text, JsonMember.Text(json, member));
                Compare("Number", read.Number, JsonMember.Number(json, member));
                Compare("Date", read.Date, JsonMember.Date(json, member));
                Compare("Boolean", read.Boolean, JsonMember.Boolean(json, member));

                void Compare<T>(string method, T database, T memory) {
                    if (!EqualityComparer<T>.Default.Equals(database, memory))
                        mismatches.Add($"{method}({json ?? "NULL"}, {member}): PostgreSQL {database}, memory {memory}");
                }
            }
        }

        mismatches.Should().BeEmpty();
    }

    [Fact]
    public async Task UntoldContext_OrderingByAJsonMember_FailsToTranslate() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        await using var db = fixture.CreateUntoldContext();
        var read = () => db.Rows.OrderBy(row => JsonMember.Number(row.Json, "a")).ToListAsync(Ct);

        var thrown = await read.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain("could not be translated");
    }

    [Fact]
    public async Task UntoldContext_FinalProjection_RunsTheBodyOnTheLoadedText() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var group = await InsertAsync("""{"a":1e5}""");

        await using var db = fixture.CreateUntoldContext();
        var read = await db.Rows.Where(row => row.Group == group)
            .Select(row => JsonMember.Number(row.Json, "a"))
            .SingleAsync(Ct);

        read.Should().Be(100000m);
    }

    private static IQueryable<T> AtLeast<T>(IQueryable<T> query, string key, decimal least)
        where T : class, IHasJsonValues {
        return query.Where(row => JsonMember.Number(row.Json, key) >= least);
    }

    /// <summary>Inserts one row per document, at positions 0, 1, …, under a fresh group the test filters by.</summary>
    private async Task<string> InsertAsync(params string?[] documents) {
        var group = Guid.CreateVersion7().ToString("N");
        await using var db = fixture.CreateContext();
        db.Rows.AddRange(documents.Select((json, position) =>
            new JsonMemberRow { Id = Guid.CreateVersion7(), Group = group, Position = position, Json = json }));
        await db.SaveChangesAsync(Ct);
        return group;
    }
}

/// <summary>
/// The inputs of the parity test: the scenarios' documents and the boundaries of the three parity questions (a number
/// with an exponent, a number beyond <see cref="decimal"/>, the text of an object or an array), each a document
/// PostgreSQL stores in a <c>jsonb</c> column.
/// </summary>
internal static class JsonMemberParityInputs {
    public static readonly string[] Members = ["a", "d", "b", "t", "0"];

    public static readonly string?[] Documents = [
        null,
        """{"a":"12.50","d":"2026-03-01","b":"true","t":"Wien"}""",
        """{"a":12.5,"b":true,"t":false}""",
        "[1,2]", """["x","y"]""", "[10,20]", "\"a\"", "5", "null", "true", "{}",
        """{"a":null,"d":null,"b":null,"t":null}""",
        """{"a":"abc","d":"abc","b":"abc"}""", """{"a":"1e5"}""", """{"a":"12,5"}""", """{"d":"2026-13-45"}""",
        """{"b":"yes"}""", """{"a":"","d":"","b":"","t":""}""",
        // a number with an exponent
        """{"a":1e5}""", """{"a":1E+2}""", """{"a":1.50E1}""", """{"a":123e-5}""", """{"a":0.05e1}""",
        """{"a":-1.5e2}""", """{"a":-0}""", """{"a":-0.0}""", """{"a":-0e3}""", """{"a":1e400}""", """{"a":1e-400}""",
        // a number beyond decimal, and the 28 digits on either side of the limit
        """{"a":"9999999999999999999999999999"}""", """{"a":"12345678901234567890123456789"}""",
        """{"a":"-0.123456789012345678901234567"}""", """{"a":"0.1234567890123456789012345678"}""",
        """{"a":"0.000000000000000000000000001"}""", """{"a":"0000000000000000000000000000001"}""",
        """{"a":1e27}""", """{"a":1e28}""", """{"a":1e-26}""", """{"a":1e-28}""",
        """{"a":79228162514264337593543950336}""", """{"a":"+5"}""", """{"a":"-0.50"}""", """{"a":"007"}""",
        """{"a":"5."}""", """{"a":".5"}""", """{"a":" 5"}""", """{"a":"12\n"}""", """{"a":"١٢"}""",
        """{"a":"5e2"}""", """{"a":"NaN"}""",
        // the text of an object or an array
        """{"a":{"b":1},"t":[1,"x"],"d":[],"b":{}}""",
        // repeated names, escapes and case
        """{"a":"1","a":"2"}""", """{"t":"\u00e9t\u00e9 \"quoted\"","T":"upper"}""",
        // dates
        """{"d":"2024-02-29"}""", """{"d":"2026-02-29"}""", """{"d":"0000-01-01"}""", """{"d":"0001-01-01"}""",
        """{"d":"9999-12-31"}""", """{"d":"2026-3-01"}""", """{"d":" 2026-03-01"}""", """{"d":"2026-03-01T00:00"}""",
        """{"d":"20260301"}""", """{"d":"2026-03-01\n"}""", """{"d":"epoch"}""", """{"d":"today"}""",
        // Booleans
        """{"b":false}""", """{"b":"false"}""", """{"b":"True"}""", """{"b":"TRUE"}""", """{"b":1}""",
        """{"b":"t"}""", """{"b":"on"}""",
        // a member named like an index, on an object
        """{"0":"7"}"""
    ];
}

/// <summary>The interface several entities share, over which a filter is written once (ADR-0122, section 3).</summary>
public interface IHasJsonValues {
    string? Json { get; }
}

/// <summary>A row whose <see cref="Json"/> is a <see cref="string"/> property mapped to a <c>jsonb</c> column.</summary>
public sealed class JsonMemberRow : IHasJsonValues {
    public Guid Id { get; set; }

    public required string Group { get; set; }

    public int Position { get; set; }

    public string? Json { get; set; }
}

public sealed class JsonMemberDbContext(DbContextOptions<JsonMemberDbContext> options) : DbContext(options) {
    public DbSet<JsonMemberRow> Rows => Set<JsonMemberRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<JsonMemberRow>(builder => {
            builder.ToTable("json_member_rows");
            builder.HasKey(row => row.Id);
            builder.HasIndex(row => row.Group);
            builder.Property(row => row.Json).HasColumnType("jsonb");
        });
    }
}

/// <summary>
/// Docker-gated PostgreSQL fixture for the <see cref="JsonMember"/> tests: starts a real PostgreSQL container when
/// Docker is available and skips (never fails) when not. Each test writes rows under a group of its own.
/// </summary>
public sealed class JsonMemberPostgreSqlFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public string ConnectionString { get; private set; } = "";

    public async ValueTask InitializeAsync() {
        PostgreSqlContainer container;
        try {
            // PostgreSQL 16 is the minimum (ADR-0177), and the first release with pg_input_is_valid.
            container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:16-alpine").Build());
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
            return;
        }

        _container = container;
        ConnectionString = container.GetConnectionString();

        await using var context = CreateContext();
        await context.Database.EnsureCreatedAsync();
        IsAvailable = true;
    }

    public async ValueTask DisposeAsync() {
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }

    public JsonMemberDbContext CreateContext() {
        return new JsonMemberDbContext(new DbContextOptionsBuilder<JsonMemberDbContext>()
            .UseNpgsql(ConnectionString)
            .UseElarionJsonMembers()
            .Options);
    }

    /// <summary>A context on the same database that was not told to translate the reads.</summary>
    public JsonMemberDbContext CreateUntoldContext() {
        return new JsonMemberDbContext(new DbContextOptionsBuilder<JsonMemberDbContext>()
            .UseNpgsql(ConnectionString)
            .Options);
    }
}
