using System.Linq.Expressions;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Elarion.Abstractions.Authorization;
using Elarion.EntityFrameworkCore.Authorization;
using Elarion.EntityFrameworkCore;
using Elarion.EntityFrameworkCore.Expressions;
using Elarion.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.Expressions;

/// <summary>
/// Pins, against a real PostgreSQL instance, that rules composed with <c>Invoke</c> translate to SQL after
/// <c>Expand()</c>, that the SQL computes what <c>rule.Invoke</c> computes in memory, that captured values become
/// parameters, and that the join-once recipe evaluates an aggregate once. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RuleTranslationIntegrationTests(PostgreSqlRulesFixture fixture)
    : IClassFixture<PostgreSqlRulesFixture> {
    private static readonly Rule<RuleInvoice, decimal> Paid =
        Rule.Create((RuleInvoice invoice) => invoice.Payments.Sum(p => p.Amount));

    private static readonly Rule<RuleInvoice, decimal> OpenAmount =
        Rule.Create((RuleInvoice invoice) => invoice.Gross - Paid.Invoke(invoice));

    private static readonly Rule<RuleInvoice, bool> IsSettled =
        Rule.Create((RuleInvoice invoice) => OpenAmount.Invoke(invoice) <= 0);

    // The same rules over the joined aggregate: the paid sum is an input, computed once per row by the join.
    private static readonly Rule<RuleInvoice, decimal, decimal> OpenGiven =
        Rule.Create((RuleInvoice invoice, decimal paid) => invoice.Gross - paid);

    private static readonly Rule<RuleInvoice, decimal, bool> IsPartiallyPaid =
        Rule.Create((RuleInvoice invoice, decimal paid) =>
            OpenGiven.Invoke(invoice, paid) > 0 && OpenGiven.Invoke(invoice, paid) < invoice.Gross);

    // Three and four inputs: the joined paid sum plus values from outside the query, each rule invoking the one below.
    private static readonly Rule<RuleInvoice, decimal, decimal, bool> IsSettledWithin =
        Rule.Create((RuleInvoice invoice, decimal paid, decimal tolerance) =>
            OpenGiven.Invoke(invoice, paid) <= tolerance);

    private static readonly Rule<RuleInvoice, decimal, decimal, decimal, InvoiceStanding> Standing =
        Rule.Create((RuleInvoice invoice, decimal paid, decimal tolerance, decimal remindFrom) =>
            IsSettledWithin.Invoke(invoice, paid, tolerance) ? InvoiceStanding.Settled
            : OpenGiven.Invoke(invoice, paid) >= remindFrom ? InvoiceStanding.Remind
            : InvoiceStanding.Open);

    private static readonly Rule<RuleBooking, BookingWindow, bool> InWindow =
        Rule.Create((RuleBooking booking, BookingWindow window) =>
            booking.Account == window.Account && booking.BookedOn >= window.From && booking.BookedOn <= window.To);

    private static readonly Rule<RuleBooking, decimal, bool> AmountAbove =
        Rule.Create((RuleBooking booking, decimal minimum) => booking.Amount > minimum);

    // A rule that reads another set names it with a placeholder (ADR-0131), so it holds no context and stays static.
    private static readonly Rule<RuleInvoice, decimal, bool> HasPaymentAbove =
        Rule.Create((RuleInvoice invoice, decimal minimum) => QuerySets.Of<RulePayment>()
            .Any(payment => payment.InvoiceId == invoice.Id && payment.Amount > minimum));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ARuleOverASetPlaceholder_IsStatic_AndTranslatesAgainstTheQueryingContext() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var db = fixture.CreateContext(ruleCheck: true, querySets: true);

        var numbers = await db.Invoices
            .Where(invoice => HasPaymentAbove.Invoke(invoice, 45m) && !IsSettled.Invoke(invoice))
            .Expand()
            .OrderBy(invoice => invoice.Number).Select(invoice => invoice.Number).ToListAsync(Ct);

        // A-1 is settled; A-4's 50 settles it with the 30; A-2 (40), A-3 (none) and A-5 (20, 30) have no such payment.
        numbers.Should().BeEmpty();
        (await db.Invoices.Where(invoice => HasPaymentAbove.Invoke(invoice, 45m)).Expand()
            .OrderBy(invoice => invoice.Number).Select(invoice => invoice.Number).ToListAsync(Ct))
            .Should().Equal("A-1", "A-4");
    }

    [Fact]
    public async Task ARuleOverASetPlaceholder_FailsByName_WhenTheContextDoesNotResolveIt() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var db = fixture.CreateContext();

        var query = () => db.Invoices.Where(invoice => HasPaymentAbove.Invoke(invoice, 45m)).Expand().ToListAsync(Ct);

        (await query.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*UseElarionQuerySets*");
    }

    [Fact]
    public async Task RuleInAFilter_TranslatesAfterExpand_AndMatchesInMemory() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var db = fixture.CreateContext();

        var query = db.Invoices
            .Where(invoice => !IsSettled.Invoke(invoice))
            .OrderBy(invoice => invoice.Number)
            .Select(invoice => invoice.Number)
            .Expand();
        var numbers = await query.ToListAsync(Ct);

        query.ToQueryString().Should().ContainEquivalentOf("sum(");
        var loaded = await LoadInvoicesAsync(db);
        numbers.Should().Equal(loaded.Where(invoice => !IsSettled.Invoke(invoice)).Select(invoice => invoice.Number));
        numbers.Should().Equal("A-2", "A-3", "A-5");
    }

    [Fact]
    public async Task RuleInAProjection_TranslatesAfterExpand_AndMatchesInMemory() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var db = fixture.CreateContext();

        var query = db.Invoices
            .OrderBy(invoice => invoice.Number)
            .Select(invoice => new OpenInvoiceRow(invoice.Number, OpenAmount.Invoke(invoice), IsSettled.Invoke(invoice)))
            .Expand();
        var rows = await query.ToListAsync(Ct);

        query.ToQueryString().Should().ContainEquivalentOf("sum(");
        var loaded = await LoadInvoicesAsync(db);
        rows.Should().Equal(loaded.Select(invoice =>
            new OpenInvoiceRow(invoice.Number, OpenAmount.Invoke(invoice), IsSettled.Invoke(invoice))));
        rows.Select(row => row.Open).Should().Equal(0m, 60m, 50m, 0m, 150m);
    }

    [Fact]
    public async Task ForgottenExpand_InAFilter_FailsTranslationNamingInvoke() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var db = fixture.CreateContext();

        var query = db.Invoices.Where(invoice => !IsSettled.Invoke(invoice));
        var load = async () => await query.ToListAsync(Ct);

        (await load.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*Invoke*could not be translated*");
    }

    [Fact]
    public async Task ForgottenExpand_RuleInAStaticFieldInTheFinalProjection_FailsNamingInvoke() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var db = fixture.CreateContext();

        var query = db.Invoices.Select(invoice => OpenAmount.Invoke(invoice));
        var load = async () => await query.ToListAsync(Ct);

        (await load.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*client projection*Rule*Invoke*");
    }

    [Fact]
    public async Task ForgottenExpand_RuleInACapturedLocalInTheFinalProjection_RunsOnTheClientWithoutTheNavigation() {
        // The hazard the documentation warns about: EF evaluates an untranslatable final projection on the client,
        // where the entity's Payments were never loaded, so the open amount silently equals the gross amount.
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var db = fixture.CreateContext();
        var openAmount = OpenAmount;

        var open = await db.Invoices
            .OrderBy(invoice => invoice.Number)
            .Select(invoice => openAmount.Invoke(invoice))
            .ToListAsync(Ct);

        open.Should().Equal(100m, 100m, 50m, 80m, 200m);
    }

    [Fact]
    public async Task RuleCheck_RefusesAnUnexpandedRule_WhereEfWouldRunItOnTheClient() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var db = fixture.CreateContext(ruleCheck: true);
        var openAmount = OpenAmount;

        // The silent case without the check: the final projection, rule in a captured local.
        var projection = () => db.Invoices.OrderBy(invoice => invoice.Number)
            .Select(invoice => new OpenInvoiceRow(invoice.Number, openAmount.Invoke(invoice), false))
            .ToListAsync(Ct);
        // And a filter, which EF refuses anyway, now with the fix in the message.
        var filter = () => db.Invoices.Where(invoice => IsSettled.Invoke(invoice)).ToListAsync(Ct);

        await projection.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not expanded*Expand()*");
        await filter.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not expanded*Expand()*");
    }

    [Fact]
    public async Task RuleCheck_LetsAnExpandedQueryThrough() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var db = fixture.CreateContext(ruleCheck: true);

        var settled = await db.Invoices.Where(invoice => IsSettled.Invoke(invoice)).OrderBy(invoice => invoice.Number)
            .Select(invoice => invoice.Number).Expand().ToListAsync(Ct);

        var loaded = await LoadInvoicesAsync(db);
        settled.Should().Equal(loaded.Where(IsSettled.Invoke).Select(invoice => invoice.Number)).And.NotBeEmpty();
    }

    [Fact]
    public async Task RulesOverThreeAndFourInputs_TranslateAfterExpand_WithCapturedValuesAsParameters() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var db = fixture.CreateContext(ruleCheck: true);
        var tolerance = 0.25m;
        var remindFrom = 120m;

        var paidByInvoice = db.Payments
            .GroupBy(payment => payment.InvoiceId)
            .Select(group => new { InvoiceId = group.Key, Paid = group.Sum(payment => payment.Amount) });
        var query = db.Invoices
            .LeftJoin(paidByInvoice, invoice => invoice.Id, paid => paid.InvoiceId,
                (invoice, paid) => new { Invoice = invoice, Paid = (decimal?)paid!.Paid ?? 0m })
            .Where(row => !IsSettledWithin.Invoke(row.Invoice, row.Paid, tolerance))
            .OrderBy(row => row.Invoice.Number)
            .Select(row => new {
                row.Invoice.Number, Status = Standing.Invoke(row.Invoice, row.Paid, tolerance, remindFrom),
            })
            .Expand();
        var sql = query.ToQueryString();
        var rows = await query.ToListAsync(Ct);

        CountSums(sql).Should().Be(1);
        Statement(sql).Should().NotContain("0.25").And.NotContain("120");
        ParameterDeclarations(sql).Should().Contain(line => line.Contains("0.25"))
            .And.Contain(line => line.Contains("120"));
        var loaded = await LoadInvoicesAsync(db);
        rows.Select(row => (row.Number, row.Status)).Should().Equal(loaded
            .Where(invoice => !IsSettledWithin.Invoke(invoice, Paid.Invoke(invoice), tolerance))
            .Select(invoice =>
                (invoice.Number, Standing.Invoke(invoice, Paid.Invoke(invoice), tolerance, remindFrom))));
        rows.Select(row => (row.Number, row.Status)).Should().Equal(
            ("A-2", InvoiceStanding.Open), ("A-3", InvoiceStanding.Open), ("A-5", InvoiceStanding.Remind));
    }

    [Fact]
    public async Task RuleCheck_RefusesUnexpandedRulesOverThreeAndFourInputs() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var db = fixture.CreateContext(ruleCheck: true);
        var tolerance = 0.25m;
        var standing = Standing;
        var settledWithin = IsSettledWithin.Expression;
        var standingExpression = Standing.Expression;

        // Each would run on the client without the check: the final projection, the rule in a captured local.
        var threeInputExpression = () => db.Invoices
            .Select(invoice => settledWithin.Invoke(invoice, 0m, tolerance)).ToListAsync(Ct);
        var fourInputRule = () => db.Invoices
            .Select(invoice => standing.Invoke(invoice, 0m, tolerance, 100m)).ToListAsync(Ct);
        var fourInputExpression = () => db.Invoices
            .Select(invoice => standingExpression.Invoke(invoice, 0m, tolerance, 100m)).ToListAsync(Ct);
        var threeInputRuleInAFilter = () => db.Invoices
            .Where(invoice => IsSettledWithin.Invoke(invoice, 0m, tolerance)).ToListAsync(Ct);

        await threeInputExpression.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not expanded*");
        await fourInputRule.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not expanded*");
        await fourInputExpression.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not expanded*");
        await threeInputRuleInAFilter.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not expanded*");
    }

    [Fact]
    public async Task ExprExpand_ExpandsAFilterWhereAHelperReturnsIt_AndPassesTheRuleCheck() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var db = fixture.CreateContext(ruleCheck: true);

        var numbers = await db.Invoices.Where(StandingIs(InvoiceStanding.Remind, 0.25m, 120m))
            .OrderBy(invoice => invoice.Number).Select(invoice => invoice.Number).ToListAsync(Ct);

        var loaded = await LoadInvoicesAsync(db);
        numbers.Should().Equal(loaded
            .Where(invoice => Standing.Invoke(invoice, Paid.Invoke(invoice), 0.25m, 120m) == InvoiceStanding.Remind)
            .Select(invoice => invoice.Number));
        numbers.Should().Equal("A-5");
    }

    [Fact]
    public async Task CapturedValue_IsSentAsAParameter_WhereAConstantIsALiteral() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var db = fixture.CreateContext();
        var booking = Expression.Parameter(typeof(RuleBooking), "booking");
        var captured = Expression.Lambda<Func<RuleBooking, bool>>(
            Expr.Inline(AmountAbove.Expression, booking, Expr.Captured(1234.5m)), booking);
        var constant = Expression.Lambda<Func<RuleBooking, bool>>(
            Expr.Inline(AmountAbove.Expression, booking, Expression.Constant(1234.5m)), booking);

        var capturedSql = db.Bookings.Where(captured).ToQueryString();
        var constantSql = db.Bookings.Where(constant).ToQueryString();
        var ids = await db.Bookings.Where(captured).OrderBy(b => b.Id).Select(b => b.Id).ToListAsync(Ct);

        Statement(capturedSql).Should().NotContain("1234.5");
        ParameterDeclarations(capturedSql).Should().ContainSingle().Which.Should().Contain("1234.5");
        Statement(constantSql).Should().Contain("1234.5");
        var loaded = await db.Bookings.OrderBy(b => b.Id).ToListAsync(Ct);
        ids.Should().Equal(loaded.Where(b => AmountAbove.Invoke(b, 1234.5m)).Select(b => b.Id)).And.NotBeEmpty();
    }

    [Fact]
    public async Task AnyOfPerAccountWindows_TranslatesWithParameters_AndMatchesInMemory() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var db = fixture.CreateContext();
        BookingWindow[] windows = [
            new("acc-1", new DateOnly(2026, 1, 1), new DateOnly(2026, 3, 31)),
            new("acc-2", new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28)),
        ];
        var inAnyWindow = Expr.AnyOf(windows.Select(window =>
            (Expression<Func<RuleBooking, bool>>)(booking => InWindow.Invoke(booking, window))));

        var query = db.Bookings.Where(inAnyWindow).OrderBy(booking => booking.Id).Select(booking => booking.Id).Expand();
        var sql = query.ToQueryString();
        var ids = await query.ToListAsync(Ct);

        // No literal at all: every account and date of every window is a parameter.
        Statement(sql).Should().NotContain("'");
        ParameterDeclarations(sql).Should().HaveCount(6);
        var loaded = await db.Bookings.OrderBy(booking => booking.Id).ToListAsync(Ct);
        ids.Should().Equal(loaded.Where(inAnyWindow.Invoke).Select(booking => booking.Id));
        ids.Should().Equal(loaded.Where(b => b.Note == "in window").Select(b => b.Id)).And.HaveCount(3);
    }

    [Fact]
    public async Task AggregateJoinedOnce_IsSummedOnce_WhereTheCorrelatedRuleSumsAtEveryUse() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        await using var db = fixture.CreateContext();

        var paidByInvoice = db.Payments
            .GroupBy(payment => payment.InvoiceId)
            .Select(group => new { InvoiceId = group.Key, Paid = group.Sum(payment => payment.Amount) });
        var joined = db.Invoices
            .LeftJoin(paidByInvoice, invoice => invoice.Id, paid => paid.InvoiceId,
                (invoice, paid) => new { Invoice = invoice, Paid = (decimal?)paid!.Paid ?? 0m })
            .Where(row => IsPartiallyPaid.Invoke(row.Invoice, row.Paid))
            .OrderBy(row => row.Invoice.Number)
            .Select(row => new OpenInvoiceRow(row.Invoice.Number, OpenGiven.Invoke(row.Invoice, row.Paid), false))
            .Expand();
        var correlated = db.Invoices
            .Where(invoice => OpenAmount.Invoke(invoice) > 0 && OpenAmount.Invoke(invoice) < invoice.Gross)
            .OrderBy(invoice => invoice.Number)
            .Select(invoice => new OpenInvoiceRow(invoice.Number, OpenAmount.Invoke(invoice), false))
            .Expand();

        var rows = await joined.ToListAsync(Ct);

        CountSums(joined.ToQueryString()).Should().Be(1);
        CountSums(correlated.ToQueryString()).Should().Be(3);
        rows.Should().Equal(await correlated.ToListAsync(Ct));
        var loaded = await LoadInvoicesAsync(db);
        rows.Should().Equal(loaded
            .Where(invoice => IsPartiallyPaid.Invoke(invoice, Paid.Invoke(invoice)))
            .Select(invoice => new OpenInvoiceRow(invoice.Number, OpenGiven.Invoke(invoice, Paid.Invoke(invoice)), false)));
        rows.Select(row => row.Number).Should().Equal("A-2", "A-5");
    }

    // A helper returning a composed filter: Expr.Expand takes the lambda, so no typed local precedes the return.
    private static Expression<Func<RuleInvoice, bool>> StandingIs(
        InvoiceStanding wanted,
        decimal tolerance,
        decimal remindFrom) {
        return Expr.Expand((RuleInvoice invoice) =>
            Standing.Invoke(invoice, Paid.Invoke(invoice), tolerance, remindFrom) == wanted);
    }

    private static async Task<List<RuleInvoice>> LoadInvoicesAsync(RulesDbContext db) {
        return await db.Invoices.Include(invoice => invoice.Payments).OrderBy(invoice => invoice.Number).ToListAsync(Ct);
    }

    private static int CountSums(string sql) {
        return Regex.Matches(sql, @"\bsum\(", RegexOptions.IgnoreCase).Count;
    }

    // ToQueryString puts one "-- @name='value'" line per parameter above the statement.
    private static string[] ParameterDeclarations(string sql) {
        return sql.Split('\n').Where(line => line.StartsWith("-- @", StringComparison.Ordinal)).ToArray();
    }

    private static string Statement(string sql) {
        return string.Join('\n', sql.Split('\n').Where(line => !line.StartsWith("--", StringComparison.Ordinal)));
    }
}

public sealed record OpenInvoiceRow(string Number, decimal Open, bool Settled);

public sealed record BookingWindow(string Account, DateOnly From, DateOnly To);

public enum InvoiceStanding {
    Settled,
    Open,
    Remind,
}

public sealed class RuleInvoice {
    public Guid Id { get; set; }
    public required string Number { get; set; }
    public decimal Gross { get; set; }
    public List<RulePayment> Payments { get; set; } = [];
}

public sealed class RulePayment {
    public Guid Id { get; set; }
    public Guid InvoiceId { get; set; }
    public decimal Amount { get; set; }
}

public sealed class RuleBooking {
    public Guid Id { get; set; }
    public required string Account { get; set; }
    public DateOnly BookedOn { get; set; }
    public decimal Amount { get; set; }
    public required string Note { get; set; }
}

public sealed class RulesDbContext(DbContextOptions<RulesDbContext> options) : DbContext(options) {
    public DbSet<RuleInvoice> Invoices => Set<RuleInvoice>();
    public DbSet<RulePayment> Payments => Set<RulePayment>();
    public DbSet<RuleBooking> Bookings => Set<RuleBooking>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<RuleInvoice>(b => {
            b.ToTable("rule_invoices");
            b.Property(i => i.Id).ValueGeneratedNever();
            b.HasMany(i => i.Payments).WithOne().HasForeignKey(p => p.InvoiceId);
        });
        modelBuilder.Entity<RulePayment>(b => {
            b.ToTable("rule_payments");
            b.Property(p => p.Id).ValueGeneratedNever();
        });
        modelBuilder.Entity<RuleBooking>(b => {
            b.ToTable("rule_bookings");
            b.Property(p => p.Id).ValueGeneratedNever();
        });
    }
}

/// <summary>
/// Starts a disposable PostgreSQL container, creates the schema and seeds the invoices and bookings the rule tests
/// read. When Docker is not available the fixture records a skip reason instead of failing.
/// </summary>
public sealed class PostgreSqlRulesFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;
    private string _connectionString = "";

    /// <summary>Gets a value indicating whether the container started and the data is seeded.</summary>
    public bool IsAvailable { get; private set; }

    /// <summary>Gets the reason the integration tests are skipped when <see cref="IsAvailable"/> is false.</summary>
    public string SkipReason { get; private set; } = "";

    public async ValueTask InitializeAsync() {
        PostgreSqlContainer container;
        try {
            // Build() validates the Docker endpoint, so it must run inside the guard too.
            container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
            return;
        }

        _container = container;
        _connectionString = container.GetConnectionString();
        await using var db = CreateContext();
        await db.Database.EnsureCreatedAsync();
        db.Invoices.AddRange(
            Invoice("A-1", 100m, 100m),
            Invoice("A-2", 100m, 40m),
            Invoice("A-3", 50m),
            Invoice("A-4", 80m, 50m, 30m),
            Invoice("A-5", 200m, 20m, 30m));
        db.Bookings.AddRange(
            Booking("acc-1", new DateOnly(2025, 12, 31), 10m, "before the window"),
            Booking("acc-1", new DateOnly(2026, 1, 1), 2000m, "in window"),
            Booking("acc-1", new DateOnly(2026, 3, 31), 20m, "in window"),
            Booking("acc-1", new DateOnly(2026, 4, 1), 30m, "after the window"),
            Booking("acc-2", new DateOnly(2026, 1, 15), 5000m, "before the window"),
            Booking("acc-2", new DateOnly(2026, 2, 14), 40m, "in window"),
            Booking("acc-3", new DateOnly(2026, 2, 14), 50m, "no window"));
        await db.SaveChangesAsync();
        IsAvailable = true;
    }

    public async ValueTask DisposeAsync() {
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }

    /// <summary>Creates a fresh context bound to the container, optionally with the unexpanded-rule check and the
    /// set placeholders resolved.</summary>
    public RulesDbContext CreateContext(bool ruleCheck = false, bool querySets = false) {
        var options = new DbContextOptionsBuilder<RulesDbContext>().UseNpgsql(_connectionString);
        if (ruleCheck) options.UseElarionRuleCheck();
        if (querySets) options.UseElarionQuerySets();

        return new RulesDbContext(options.Options);
    }

    private static RuleInvoice Invoice(string number, decimal gross, params decimal[] payments) {
        var invoice = new RuleInvoice { Id = Guid.CreateVersion7(), Number = number, Gross = gross };
        foreach (var amount in payments) {
            invoice.Payments.Add(new RulePayment { Id = Guid.CreateVersion7(), InvoiceId = invoice.Id, Amount = amount });
        }

        return invoice;
    }

    private static RuleBooking Booking(string account, DateOnly bookedOn, decimal amount, string note) {
        return new RuleBooking {
            Id = Guid.CreateVersion7(), Account = account, BookedOn = bookedOn, Amount = amount, Note = note,
        };
    }
}
