using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Pipeline;
using Elarion.Paging;
using Elarion.Sql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The acceptance scenarios of spec 0031 (paging on the SQL session), run against every supported database by a derived
/// class: one test per scenario, named after it. Every expected order is the order a hand-written <c>ORDER BY</c> gives
/// on the same database, so a test asserts what the page call adds, not how a database orders text.
/// </summary>
public abstract class SqlPagingTests {
    private static readonly SqlSortMap<PagingOrder> Sort = SqlSortMap<PagingOrder>
        .CreateBuilder("createdAt", PagingOrder.SortBy.CreatedAt, SortDirection.Descending)
        .ThenBy(PagingOrder.SortBy.Id, SortDirection.Descending)
        .Add("customer", PagingOrder.SortBy.Customer)
        .ThenBy(PagingOrder.SortBy.Id)
        .Add("amount", PagingOrder.SortBy.Amount)
        .ThenBy(PagingOrder.SortBy.Id)
        .Add("status", PagingOrder.SortBy.Status)
        .ThenBy(PagingOrder.SortBy.Id)
        .Add("priority", PagingOrder.SortBy.Priority)
        .ThenBy(PagingOrder.SortBy.Id)
        .Add("rush", PagingOrder.SortBy.Rush)
        .ThenBy(PagingOrder.SortBy.Id)
        .Build();

    private static readonly SqlSortMap<PagingOrderCopy> CopySort = SqlSortMap<PagingOrderCopy>
        .CreateBuilder("createdAt", PagingOrderCopy.SortBy.CreatedAt, SortDirection.Descending)
        .ThenBy(PagingOrderCopy.SortBy.Id, SortDirection.Descending)
        .Build();

    // Spec 0087: a family whose keys are known only at run time; "built" and "other" order by one column.
    private static readonly SqlSortMap<PagingOrder> FamilySort = SqlSortMap<PagingOrder>
        .CreateBuilder("createdAt", PagingOrder.SortBy.CreatedAt, SortDirection.Descending)
        .ThenBy(PagingOrder.SortBy.Id, SortDirection.Descending)
        .Add("customer", PagingOrder.SortBy.Customer).ThenBy(PagingOrder.SortBy.Id)
        .AddFamily("field:").ThenBy(PagingOrder.SortBy.Id)
        .Build();

    private static SqlSortMap<PagingOrder> BoundFamilySort => FamilySort.WithFamily("field:", static name => name switch {
        "built" or "other" => PagingOrder.SortBy.Amount,
        "kind" => PagingOrder.SortBy.Status,
        _ => null
    });

    private static readonly string[] Customers = ["Cleo", "ada", "Bob", "dan", "Eve"];

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract bool IsAvailable { get; }

    protected abstract string SkipReason { get; }

    /// <summary>The statements one round trip carries for a page without a row: both where they are sent together.</summary>
    protected abstract int StatementsOfAnEmptyOffsetPage { get; }

    /// <summary>A scoped session over the database, as a handler gets one.</summary>
    private protected abstract SqlSession NewSession();

    protected void SkipUnlessAvailable() {
        Assert.SkipUnless(IsAvailable, SkipReason);
    }

    // 25 orders: amounts repeat every 7 rows (ties), customers every 5, so every key but the instant has ties.
    private async Task<string> SeedAsync(int count = 25) {
        var batch = "b" + Guid.CreateVersion7().ToString("N");
        var start = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        var rows = new List<PagingOrder>(count);
        for (var i = 0; i < count; i++)
            rows.Add(new PagingOrder {
                Id = new PagingOrderId(Guid.CreateVersion7()),
                Batch = batch,
                Customer = Customers[i % Customers.Length],
                Amount = i % 7,
                CreatedAt = start.AddMinutes(i),
                Status = (PagingStatus)(i % 3),
                Priority = (PagingPriority)(i % 3 + 1),
                Rush = i % 2 == 0,
                Note = i % 4 == 0 ? null : "note"
            });

        await using var session = NewSession();
        await session.InsertManyAsync(rows, cancellationToken: Ct);
        return batch;
    }

    private static SqlStatement Orders(string batch) {
        return new SqlStatement($"{PagingOrder.Select} WHERE batch = {batch}");
    }

    // The ids in the order a hand-written statement gives on the same database.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Elarion.Sql", "ELSQL042",
        Justification = "The ORDER BY is the test's expected order, a constant of each test case, never request input.")]
    private async Task<List<PagingOrderId>> HandWrittenAsync(string batch, string orderBy) {
        await using var session = NewSession();
        var rows = await session.QueryAsync<PagingOrder>(
            $"{PagingOrder.Select} WHERE batch = {batch} ORDER BY {SqlStatement.Verbatim(orderBy)}", Ct);
        return [.. rows.Select(static row => row.Id)];
    }

    private static OffsetPageRequest Offset(int page, int size = 10, string? sort = null) {
        return new OffsetPageRequest { Page = page, Size = size, Sort = sort };
    }

    private static KeysetPageRequest Keyset(string? after = null, string? before = null, int size = 10) {
        return new KeysetPageRequest { After = after, Before = before, Size = size };
    }

    // ---- Read a numbered page with its total ------------------------------------------------------

    [Fact]
    public async Task OffsetPage_SecondPage_ReturnsItsRowsInTheSort_WithTheTotalAndBothFlags() {
        SkipUnlessAvailable();
        var batch = await SeedAsync();
        var expected = await HandWrittenAsync(batch, "amount DESC, id ASC");

        await using var session = NewSession();
        var page = await session.QueryOffsetPageAsync(Orders(batch), Offset(2, sort: "-amount"), Sort, cancellationToken: Ct);

        page.Items.Select(static row => row.Id).Should().Equal(expected.Skip(10).Take(10));
        page.Page.Should().Be(2);
        page.Size.Should().Be(10);
        page.Total.Should().Be(25);
        page.HasPrevious.Should().BeTrue();
        page.HasNext.Should().BeTrue();
    }

    [Fact]
    public async Task Pages_TakeTheCancellationTokenAfterTheSort_AndHonorIt() {
        SkipUnlessAvailable();
        var batch = await SeedAsync(12);
        await using var session = NewSession();

        (await session.QueryOffsetPageAsync(Orders(batch), Offset(1), Sort, Ct)).Total.Should().Be(12);
        (await session.QueryKeysetPageAsync(Orders(batch), Keyset(), Sort, Ct)).Items.Should().HaveCount(10);
        (await session.QueryKeysetPageAsync(Orders(batch), Keyset(), Sort, "amount", Ct)).Items[0].Amount.Should().Be(0);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var offset = async () => await session.QueryOffsetPageAsync(Orders(batch), Offset(1), Sort, cancelled.Token);
        var keyset = async () => await session.QueryKeysetPageAsync(Orders(batch), Keyset(), Sort, "amount", cancelled.Token);
        await offset.Should().ThrowAsync<OperationCanceledException>();
        await keyset.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task OffsetPage_LastPage_ReturnsTheRest_AndHasNoNext() {
        SkipUnlessAvailable();
        var batch = await SeedAsync();

        await using var session = NewSession();
        var page = await session.QueryOffsetPageAsync(Orders(batch), Offset(3), Sort, cancellationToken: Ct);

        page.Items.Should().HaveCount(5);
        page.Total.Should().Be(25);
        page.HasNext.Should().BeFalse();
        page.HasPrevious.Should().BeTrue();
    }

    [Fact]
    public async Task OffsetPage_PastTheEnd_ReturnsNoRows_WithTheTotal() {
        SkipUnlessAvailable();
        var batch = await SeedAsync();

        await using var session = NewSession();
        var page = await session.QueryOffsetPageAsync(Orders(batch), Offset(9), Sort, cancellationToken: Ct);

        page.Items.Should().BeEmpty();
        page.Total.Should().Be(25);
        page.HasNext.Should().BeFalse();
        page.HasPrevious.Should().BeTrue();
    }

    [Fact]
    public async Task OffsetPage_NoMatchingRow_ReturnsAnEmptyPage_InOneRoundTrip() {
        SkipUnlessAvailable();
        var batch = "none" + Guid.CreateVersion7().ToString("N");
        var listener = new CountingListener(batch);
        using var subscription = SqlCommandListeners.Add(listener);

        await using var session = NewSession();
        var page = await session.QueryOffsetPageAsync(Orders(batch), Offset(1), Sort, cancellationToken: Ct);

        page.Items.Should().BeEmpty();
        page.Page.Should().Be(1);
        page.Size.Should().Be(10);
        page.Total.Should().Be(0);
        page.HasNext.Should().BeFalse();
        page.HasPrevious.Should().BeFalse();
        listener.Count.Should().Be(StatementsOfAnEmptyOffsetPage);
    }

    [Fact]
    public async Task OffsetPage_SizeAboveTheMaximum_IsClampedToIt_AndReported() {
        SkipUnlessAvailable();
        var batch = await SeedAsync();

        await using var session = NewSession();
        var page = await session.QueryOffsetPageAsync(Orders(batch), Offset(1, size: 500), Sort, maxSize: 7, Ct);

        page.Items.Should().HaveCount(7);
        page.Size.Should().Be(7);
        page.HasNext.Should().BeTrue();
    }

    [Fact]
    public async Task OffsetPage_SizeBelowOne_ReadsTheFallbackSize_CappedAtTheMaximum_AndReportsIt() {
        SkipUnlessAvailable();
        var batch = await SeedAsync();

        await using var session = NewSession();
        var fallback = await session.QueryOffsetPageAsync(Orders(batch), Offset(1, size: 0), Sort, cancellationToken: Ct);
        var capped = await session.QueryOffsetPageAsync(Orders(batch), Offset(1, size: -3), Sort, maxSize: 5, Ct);

        fallback.Items.Should().HaveCount(PageSize.Fallback);
        fallback.Size.Should().Be(PageSize.Fallback);
        capped.Items.Should().HaveCount(5);
        capped.Size.Should().Be(5);
    }

    [Fact]
    public async Task OffsetPage_HostilePageNumber_ReturnsAnEmptyPage() {
        SkipUnlessAvailable();
        var batch = await SeedAsync();

        await using var session = NewSession();
        var page = await session.QueryOffsetPageAsync(Orders(batch), Offset(int.MaxValue, size: 100), Sort, cancellationToken: Ct);

        page.Items.Should().BeEmpty();
        page.Total.Should().Be(25);
        page.HasNext.Should().BeFalse();
    }

    [Fact]
    public async Task OffsetPage_PageBelowOne_IsTheFirstPage() {
        SkipUnlessAvailable();
        var batch = await SeedAsync();
        var expected = await HandWrittenAsync(batch, "created_at DESC, id DESC");

        await using var session = NewSession();
        var page = await session.QueryOffsetPageAsync(Orders(batch), Offset(0), Sort, cancellationToken: Ct);

        page.Items.Select(static row => row.Id).Should().Equal(expected.Take(10));
        page.Page.Should().Be(1);
        page.HasPrevious.Should().BeFalse();
    }

    // ---- Sort by an allowed key ---------------------------------------------------------------------

    [Theory]
    [InlineData(null, "created_at DESC, id DESC")]
    [InlineData("createdAt", "created_at DESC, id DESC")]
    [InlineData("+createdAt", "created_at ASC, id DESC")]
    [InlineData("CUSTOMER", "customer ASC, id ASC")]
    [InlineData("-customer", "customer DESC, id ASC")]
    [InlineData("amount", "amount ASC, id ASC")]
    [InlineData("status", "status ASC, id ASC")]
    [InlineData("-priority", "priority DESC, id ASC")]
    [InlineData("rush", "rush ASC, id ASC")]
    [InlineData("customer,-amount", "customer ASC, amount DESC, id ASC")]
    [InlineData(" -status , priority , amount ", "status DESC, priority ASC, amount ASC, id ASC")]
    public async Task OffsetPage_AllowedSort_OrdersEveryPageAsTheHandWrittenStatement(string? sort, string orderBy) {
        SkipUnlessAvailable();
        var batch = await SeedAsync();
        var expected = await HandWrittenAsync(batch, orderBy);

        await using var session = NewSession();
        var ids = new List<PagingOrderId>();
        for (var number = 1; number <= 3; number++) {
            var page = await session.QueryOffsetPageAsync(Orders(batch), Offset(number, sort: sort), Sort, cancellationToken: Ct);
            ids.AddRange(page.Items.Select(static row => row.Id));
        }

        ids.Should().Equal(expected);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("amount,amount")]
    [InlineData("customer,amount,status,priority")]
    [InlineData("amount,")]
    public async Task OffsetPage_RefusedSort_FallsBackToTheDefault_AndValidateRefusesIt(string sort) {
        SkipUnlessAvailable();
        var batch = await SeedAsync();
        var expected = await HandWrittenAsync(batch, "created_at DESC, id DESC");

        await using var session = NewSession();
        var page = await session.QueryOffsetPageAsync(Orders(batch), Offset(1, sort: sort), Sort, cancellationToken: Ct);

        page.Items.Select(static row => row.Id).Should().Equal(expected.Take(10));
        var refusal = Sort.Validate(sort);
        refusal!.Kind.Should().Be(ErrorKind.Validation);
        refusal.Code.Should().Be(PagingErrorCodes.SortKeyUnknown);
        Sort.Validate("customer,-amount").Should().BeNull();
    }

    [Fact]
    public async Task OffsetPage_SortCarryingSql_NeverReachesTheStatement() {
        SkipUnlessAvailable();
        var batch = await SeedAsync();
        const string Hostile = "amount; DELETE FROM paging_orders; --";
        var listener = new CountingListener(batch);
        using var subscription = SqlCommandListeners.Add(listener);

        await using var session = NewSession();
        var page = await session.QueryOffsetPageAsync(Orders(batch), Offset(1, sort: Hostile), Sort, cancellationToken: Ct);

        page.Total.Should().Be(25);
        listener.Texts.Should().AllSatisfy(text => text.Should().NotContain("DELETE"));
        (await session.QueryCountAsync(Orders(batch), Ct)).Should().Be(25);
        Sort.Validate(Hostile).Should().NotBeNull();
    }

    // ---- Page through a list by cursor --------------------------------------------------------------

    [Theory]
    [InlineData(null, "created_at DESC, id DESC")]
    [InlineData("+createdAt", "created_at ASC, id DESC")]
    [InlineData("amount", "amount ASC, id ASC")]
    [InlineData("-customer", "customer DESC, id ASC")]
    [InlineData("status", "status ASC, id ASC")]
    [InlineData("priority", "priority ASC, id ASC")]
    [InlineData("-rush", "rush DESC, id ASC")]
    [InlineData("customer,-amount", "customer ASC, amount DESC, id ASC")]
    [InlineData("-status,priority,-createdAt", "status DESC, priority ASC, created_at DESC, id DESC")]
    public async Task KeysetPage_Forward_VisitsEveryRowOnce_InTheSortsOrder(string? sort, string orderBy) {
        SkipUnlessAvailable();
        var batch = await SeedAsync();
        var expected = await HandWrittenAsync(batch, orderBy);

        await using var session = NewSession();
        var ids = new List<PagingOrderId>();
        var flags = new List<(bool HasPrevious, bool HasNext)>();
        string? after = null;
        do {
            var page = await session.QueryKeysetPageAsync(Orders(batch), Keyset(after, size: 7), Sort, sort, cancellationToken: Ct);
            ids.AddRange(page.Items.Select(static row => row.Id));
            flags.Add((page.HasPrevious, page.HasNext));
            after = page.HasNext ? page.EndCursor : null;
        } while (after is not null);

        ids.Should().Equal(expected);
        flags.Should().Equal((false, true), (true, true), (true, true), (true, false));
    }

    [Theory]
    [InlineData(null, "created_at DESC, id DESC")]
    [InlineData("customer,-amount", "customer ASC, amount DESC, id ASC")]
    public async Task KeysetPage_Before_ReturnsThePreviousPage_InTheSortsOrder(string? sort, string orderBy) {
        SkipUnlessAvailable();
        var batch = await SeedAsync();
        var expected = await HandWrittenAsync(batch, orderBy);

        await using var session = NewSession();
        var first = await session.QueryKeysetPageAsync(Orders(batch), Keyset(), Sort, sort, cancellationToken: Ct);
        var second = await session.QueryKeysetPageAsync(Orders(batch), Keyset(after: first.EndCursor), Sort, sort, cancellationToken: Ct);
        var back = await session.QueryKeysetPageAsync(Orders(batch), Keyset(before: second.StartCursor), Sort, sort, cancellationToken: Ct);

        second.Items.Select(static row => row.Id).Should().Equal(expected.Skip(10).Take(10));
        back.Items.Select(static row => row.Id).Should().Equal(expected.Take(10));
        back.HasPrevious.Should().BeFalse();
        back.HasNext.Should().BeTrue();
        back.StartCursor.Should().Be(first.StartCursor);
        back.EndCursor.Should().Be(first.EndCursor);
    }

    [Fact]
    public async Task KeysetPage_BeforeASecondPageOfMore_HasAPrevious() {
        SkipUnlessAvailable();
        var batch = await SeedAsync();
        var expected = await HandWrittenAsync(batch, "created_at DESC, id DESC");

        await using var session = NewSession();
        var first = await session.QueryKeysetPageAsync(Orders(batch), Keyset(size: 5), Sort, cancellationToken: Ct);
        var second = await session.QueryKeysetPageAsync(Orders(batch), Keyset(after: first.EndCursor, size: 5), Sort, cancellationToken: Ct);
        var third = await session.QueryKeysetPageAsync(Orders(batch), Keyset(after: second.EndCursor, size: 5), Sort, cancellationToken: Ct);
        var back = await session.QueryKeysetPageAsync(Orders(batch), Keyset(before: third.StartCursor, size: 5), Sort, cancellationToken: Ct);

        back.Items.Select(static row => row.Id).Should().Equal(expected.Skip(5).Take(5));
        back.HasPrevious.Should().BeTrue();
        back.HasNext.Should().BeTrue();
    }

    [Fact]
    public async Task KeysetPage_NoMatchingRow_ReturnsTheEmptyPage() {
        SkipUnlessAvailable();

        await using var session = NewSession();
        var page = await session.QueryKeysetPageAsync(Orders("none"), Keyset(), Sort, cancellationToken: Ct);

        page.Should().BeEquivalentTo(Page<PagingOrder>.Empty);
    }

    [Fact]
    public async Task KeysetPage_SizeAboveTheMaximum_IsClampedToIt() {
        SkipUnlessAvailable();
        var batch = await SeedAsync();

        await using var session = NewSession();
        var page = await session.QueryKeysetPageAsync(Orders(batch), Keyset(size: 50), Sort, maxSize: 4, cancellationToken: Ct);

        page.Items.Should().HaveCount(4);
        page.HasNext.Should().BeTrue();
    }

    // ---- Refuse a cursor that does not belong ---------------------------------------------------------

    [Theory]
    [InlineData("not a cursor")]
    [InlineData("AAAA")]
    [InlineData("AgAAAAA")]
    public async Task KeysetPage_MalformedCursor_IsRefused(string cursor) {
        SkipUnlessAvailable();
        var batch = await SeedAsync(3);

        await using var session = NewSession();
        var act = async () => await session.QueryKeysetPageAsync(Orders(batch), Keyset(after: cursor), Sort, cancellationToken: Ct);

        await act.Should().ThrowAsync<MalformedCursorException>();
    }

    [Fact]
    public async Task KeysetPage_TruncatedOrExtendedCursor_IsRefused() {
        SkipUnlessAvailable();
        var batch = await SeedAsync(3);
        await using var session = NewSession();
        var page = await session.QueryKeysetPageAsync(Orders(batch), Keyset(size: 1), Sort, cancellationToken: Ct);
        var bytes = System.Buffers.Text.Base64Url.DecodeFromChars(page.EndCursor);

        var truncated = System.Buffers.Text.Base64Url.EncodeToString(bytes.AsSpan(0, bytes.Length - 1));
        var extended = System.Buffers.Text.Base64Url.EncodeToString([.. bytes, 0]);

        var actTruncated = async () =>
            await session.QueryKeysetPageAsync(Orders(batch), Keyset(after: truncated), Sort, cancellationToken: Ct);
        var actExtended = async () =>
            await session.QueryKeysetPageAsync(Orders(batch), Keyset(after: extended), Sort, cancellationToken: Ct);
        await actTruncated.Should().ThrowAsync<MalformedCursorException>();
        await actExtended.Should().ThrowAsync<MalformedCursorException>();
    }

    [Theory]
    [InlineData("+createdAt")]
    [InlineData("amount")]
    [InlineData("createdAt,amount")]
    public async Task KeysetPage_CursorOfAnotherSort_IsRefused(string otherSort) {
        SkipUnlessAvailable();
        var batch = await SeedAsync(5);

        await using var session = NewSession();
        var page = await session.QueryKeysetPageAsync(Orders(batch), Keyset(size: 2), Sort, cancellationToken: Ct);
        var act = async () =>
            await session.QueryKeysetPageAsync(Orders(batch), Keyset(after: page.EndCursor), Sort, otherSort, cancellationToken: Ct);

        await act.Should().ThrowAsync<MalformedCursorException>();
    }

    [Fact]
    public async Task KeysetPage_CursorOfAnotherRecord_IsRefused() {
        SkipUnlessAvailable();
        var batch = await SeedAsync(5);

        await using var session = NewSession();
        var copies = await session.QueryKeysetPageAsync<PagingOrderCopy>(
            $"{PagingOrderCopy.Select} WHERE batch = {batch}", Keyset(size: 2), CopySort, cancellationToken: Ct);
        var act = async () =>
            await session.QueryKeysetPageAsync(Orders(batch), Keyset(after: copies.EndCursor), Sort, cancellationToken: Ct);

        copies.Items.Should().HaveCount(2);
        await act.Should().ThrowAsync<MalformedCursorException>();
    }

    // ---- Sort by a key known only at run time (spec 0087) -------------------------------------------

    [Theory]
    [InlineData("-field:built", "amount DESC, id ASC")]
    [InlineData("FIELD:built", "amount ASC, id ASC")]
    [InlineData("customer,-field:kind", "customer ASC, status DESC, id ASC")]
    [InlineData("field:kind,-customer", "status ASC, customer DESC, id ASC")]
    public async Task OffsetPage_FamilyKey_OrdersByTheResolvedColumn_ThenTheFamilysTiebreakers(string sort, string orderBy) {
        SkipUnlessAvailable();
        var batch = await SeedAsync();
        var expected = await HandWrittenAsync(batch, orderBy);

        await using var session = NewSession();
        var ids = new List<PagingOrderId>();
        for (var number = 1; number <= 3; number++) {
            var page = await session.QueryOffsetPageAsync(
                Orders(batch), Offset(number, sort: sort), BoundFamilySort, cancellationToken: Ct);
            ids.AddRange(page.Items.Select(static row => row.Id));
        }

        ids.Should().Equal(expected);
        BoundFamilySort.Validate(sort).Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("field,")]
    [InlineData("my field:")]
    [InlineData("+field:")]
    [InlineData("-field:")]
    public void Family_WithAPrefixThatCannotBeRead_IsRefusedWhenDeclared(string prefix) {
        var builder = SqlSortMap<PagingOrder>.CreateBuilder("createdAt", PagingOrder.SortBy.CreatedAt);

        var act = () => builder.AddFamily(prefix);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Map_WhoseKeysWouldReadTwoWays_IsRefusedWhenBuilt_AndAnUndeclaredFamilyCannotBeBound() {
        var keyFirst = () => SqlSortMap<PagingOrder>.CreateBuilder("createdAt", PagingOrder.SortBy.CreatedAt)
            .Add("fieldOrder", PagingOrder.SortBy.Amount).AddFamily("field").Build();
        var familyFirst = () => SqlSortMap<PagingOrder>.CreateBuilder("createdAt", PagingOrder.SortBy.CreatedAt)
            .AddFamily("field:").AddFamily("FIELD:x:").Build();

        keyFirst.Should().Throw<ArgumentException>();
        familyFirst.Should().Throw<ArgumentException>();
        var unknown = () => FamilySort.WithFamily("calc:", static _ => null);
        unknown.Should().Throw<ArgumentException>().WithParameterName("prefix");
        FamilySort.KeyFamilies.Should().Equal(new SortKeyFamily("field:", SortDirection.Ascending));
    }

    [Fact]
    public async Task KeysetPage_FamilyKey_VisitsEveryRowOnce_InTheResolvedOrder() {
        SkipUnlessAvailable();
        var batch = await SeedAsync();
        var expected = await HandWrittenAsync(batch, "amount DESC, id ASC");

        await using var session = NewSession();
        var ids = new List<PagingOrderId>();
        string? after = null;
        do {
            var page = await session.QueryKeysetPageAsync(
                Orders(batch), Keyset(after, size: 7), BoundFamilySort, "-field:built", cancellationToken: Ct);
            ids.AddRange(page.Items.Select(static row => row.Id));
            after = page.HasNext ? page.EndCursor : null;
        } while (after is not null);

        ids.Should().Equal(expected);
    }

    [Theory]
    [InlineData("field:other")]
    [InlineData("amount")]
    public async Task KeysetPage_CursorOfAFamilyKey_IsRefusedForAnotherKeyOfTheSameColumn(string otherSort) {
        SkipUnlessAvailable();
        var batch = await SeedAsync(5);
        var amountSort = SqlSortMap<PagingOrder>
            .CreateBuilder("amount", PagingOrder.SortBy.Amount).ThenBy(PagingOrder.SortBy.Id)
            .AddFamily("field:").ThenBy(PagingOrder.SortBy.Id)
            .Build()
            .WithFamily("field:", static name =>
                name.Equals("built", StringComparison.OrdinalIgnoreCase) || name == "other" ? PagingOrder.SortBy.Amount : null);

        await using var session = NewSession();
        var page = await session.QueryKeysetPageAsync(Orders(batch), Keyset(size: 2), amountSort, "field:built", cancellationToken: Ct);
        // The same key in another case is the same key: its cursor reads.
        var sameKey = await session.QueryKeysetPageAsync(
            Orders(batch), Keyset(after: page.EndCursor, size: 2), amountSort, "FIELD:Built", cancellationToken: Ct);
        var act = async () => await session.QueryKeysetPageAsync(
            Orders(batch), Keyset(after: page.EndCursor), amountSort, otherSort, cancellationToken: Ct);

        sameKey.Items.Should().HaveCount(2);
        await act.Should().ThrowAsync<MalformedCursorException>();
    }

    [Fact]
    public async Task Pages_FamilyKeyWithoutABoundResolver_ApplyTheDefaultOrder_AndValidateRefusesIt() {
        SkipUnlessAvailable();
        var batch = await SeedAsync();
        var expected = await HandWrittenAsync(batch, "created_at DESC, id DESC");

        await using var session = NewSession();
        var offset = await session.QueryOffsetPageAsync(
            Orders(batch), Offset(1, sort: "field:built"), FamilySort, cancellationToken: Ct);
        var keyset = await session.QueryKeysetPageAsync(
            Orders(batch), Keyset(), FamilySort, "field:built", cancellationToken: Ct);

        offset.Items.Select(static row => row.Id).Should().Equal(expected.Take(10));
        keyset.Items.Select(static row => row.Id).Should().Equal(expected.Take(10));
        var refusal = FamilySort.Validate("field:built");
        refusal!.Code.Should().Be(PagingErrorCodes.SortKeyUnknown);
        refusal.Message.Should().Be("Unknown sort key 'field:built'. Allowed keys: createdAt, customer, field:*.");
        BoundFamilySort.Validate("field:unknown").Should().NotBeNull();
    }

    [Fact]
    public async Task KeysetPage_CursorOfADeclaredKey_KeepsTheTagItHadBeforeFamilies() {
        SkipUnlessAvailable();
        var batch = await SeedAsync(3);
        // One column and no tiebreaker, so the cursor holds the tag and the amount 0 of the first row only.
        var plain = SqlSortMap<PagingOrder>.CreateBuilder("amount", PagingOrder.SortBy.Amount).Build();
        var withFamily = SqlSortMap<PagingOrder>.CreateBuilder("amount", PagingOrder.SortBy.Amount)
            .AddFamily("field:")
            .Build()
            .WithFamily("field:", static _ => PagingOrder.SortBy.Amount);

        await using var session = NewSession();
        var before = await session.QueryKeysetPageAsync(Orders(batch), Keyset(size: 1), plain, cancellationToken: Ct);
        var after = await session.QueryKeysetPageAsync(Orders(batch), Keyset(size: 1), withFamily, "amount", cancellationToken: Ct);

        // Pinned: the cursor a declared key wrote before spec 0087, so a client's stored cursor still reads.
        before.EndCursor.Should().Be(PinnedAmountCursor);
        after.EndCursor.Should().Be(PinnedAmountCursor);
    }

    private const string PinnedAmountCursor = "Ahcd1gAAAAAA";

    // ---- Count a statement --------------------------------------------------------------------------

    [Fact]
    public async Task QueryCount_CountsTheRowsOfTheStatement_WithItsParameters() {
        SkipUnlessAvailable();
        var batch = await SeedAsync();

        await using var session = NewSession();
        var all = await session.QueryCountAsync(Orders(batch), Ct);
        var some = await session.QueryCountAsync($"{PagingOrder.Select} WHERE batch = {batch} AND amount > {4}", Ct);

        all.Should().Be(25);
        some.Should().Be(6);
    }

    [Fact]
    public async Task KeysetPage_WithATotal_TakesItFromTheCount() {
        SkipUnlessAvailable();
        var batch = await SeedAsync();

        await using var session = NewSession();
        var page = await session.QueryKeysetPageAsync(Orders(batch), Keyset(), Sort, cancellationToken: Ct);
        var counted = page with { Total = (int)await session.QueryCountAsync(Orders(batch), Ct) };

        counted.Total.Should().Be(25);
        counted.Items.Should().HaveCount(10);
    }

    // ---- The statements a page runs (ADR-0168) ------------------------------------------------------

    [Fact]
    public async Task Pages_RunTheDescribedDerivedTableRead_ThenTheirOrderSeekAndLimit() {
        SkipUnlessAvailable();
        var batch = await SeedAsync(12);
        var listener = new CountingListener(batch);
        using var subscription = SqlCommandListeners.Add(listener);
        var described = SqlPagingExtensions.PagePrefix + Orders(batch).Text + SqlPagingExtensions.PageSuffix;

        await using var session = NewSession();
        await session.QueryOffsetPageAsync(Orders(batch), Offset(1, size: 5), Sort, cancellationToken: Ct);
        var first = await session.QueryKeysetPageAsync(Orders(batch), Keyset(size: 5), Sort, cancellationToken: Ct);
        await session.QueryKeysetPageAsync(Orders(batch), Keyset(before: first.EndCursor, size: 5), Sort, cancellationToken: Ct);

        listener.Texts.Should().HaveCount(4);
        listener.Texts[0].Should().Be(SqlPagingExtensions.CountPrefix + Orders(batch).Text + SqlPagingExtensions.CountSuffix);
        listener.Texts.Skip(1).Should().AllSatisfy(text => text.Should().StartWith(described + " "));
        listener.Texts[3].Should().EndWith("ORDER BY created_at ASC, id ASC LIMIT @p3");
    }

    // ---- SqlOrderBy over a nullable column (ADR-0168) ----------------------------------------------

    [Theory]
    [InlineData(false, SqlNullOrder.First, true)]
    [InlineData(false, SqlNullOrder.Last, false)]
    [InlineData(true, SqlNullOrder.First, true)]
    [InlineData(true, SqlNullOrder.Last, false)]
    public async Task OrderBy_ExplicitNullOrder_PutsTheNullsAtTheSameEndOnEveryDatabase(
        bool descending, SqlNullOrder nulls, bool nullsFirst) {
        SkipUnlessAvailable();
        var batch = await SeedAsync(12);
        var order = SqlOrderBy.By(PagingOrder.SqlColumns.Note, descending, nulls).ThenAscending(PagingOrder.SqlColumns.Id);

        await using var session = NewSession();
        var rows = await session.QueryAsync<PagingOrder>($"{PagingOrder.Select} WHERE batch = {batch} {order}", Ct);

        // Rows 0, 4 and 8 have no note.
        var notes = rows.Select(static row => row.Note is null).ToList();
        notes.Should().Equal(nullsFirst
            ? [true, true, true, .. Enumerable.Repeat(false, 9)]
            : [.. Enumerable.Repeat(false, 9), true, true, true]);
    }

    [Theory]
    [InlineData(SqlNullOrder.Default)]
    [InlineData(SqlNullOrder.First)]
    [InlineData(SqlNullOrder.Last)]
    public async Task OrderBy_Reversed_ReadsTheRowsInExactlyTheReverseOrder(SqlNullOrder nulls) {
        SkipUnlessAvailable();
        var batch = await SeedAsync(12);
        var order = SqlOrderBy.Ascending(PagingOrder.SqlColumns.Note, nulls).ThenDescending(PagingOrder.SqlColumns.Id);

        await using var session = NewSession();
        var forward = await session.QueryAsync<PagingOrder>($"{PagingOrder.Select} WHERE batch = {batch} {order}", Ct);
        var backward = await session.QueryAsync<PagingOrder>(
            $"{PagingOrder.Select} WHERE batch = {batch} {order.Reversed()}", Ct);

        backward.Select(static row => row.Id).Should().Equal(forward.Select(static row => row.Id).Reverse());
    }

    // ---- In the unit of work ------------------------------------------------------------------------

    [Fact]
    public async Task Pages_InATransaction_SeeItsUncommittedRows() {
        SkipUnlessAvailable();
        var batch = await SeedAsync(3);

        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await session.InsertAsync(new PagingOrder {
            Id = new PagingOrderId(Guid.CreateVersion7()),
            Batch = batch,
            Customer = "new",
            Amount = 99,
            CreatedAt = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)
        }, Ct);

        var offset = await session.QueryOffsetPageAsync(Orders(batch), Offset(1), Sort, cancellationToken: Ct);
        var keyset = await session.QueryKeysetPageAsync(Orders(batch), Keyset(), Sort, cancellationToken: Ct);
        await scope.RollbackAsync(Ct);

        offset.Total.Should().Be(4);
        offset.Items[0].Customer.Should().Be("new");
        keyset.Items[0].Customer.Should().Be("new");
    }

    // Counts the commands that carry the batch, as the test fixture's statement counter would.
    private sealed class CountingListener(string batch) : ISqlCommandListener {
        private readonly List<string> _texts = [];

        public int Count {
            get {
                lock (_texts) return _texts.Count;
            }
        }

        public IReadOnlyList<string> Texts {
            get {
                lock (_texts) return [.. _texts];
            }
        }

        public void OnCommand(DbCommand command) {
            foreach (DbParameter parameter in command.Parameters)
                if (Equals(parameter.Value, batch)) {
                    lock (_texts) _texts.Add(command.CommandText);
                    return;
                }
        }
    }
}
