using System.Data.Common;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.MultiTenancy;
using Elarion.Sql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The acceptance scenarios of spec 0091 that hold on every supported database: the insert from a query, the copy-in of
/// a stream and the tenant of both. A derived class per database.
/// </summary>
public abstract class SqlInsertFromTests {
    /// <summary>The tables, with the one type the databases spell differently as <c>{identity}</c>.</summary>
    private const string SchemaTemplate =
        """
        CREATE TABLE import_lines (
            import_id uuid NOT NULL,
            line int NOT NULL,
            sku text NOT NULL,
            quantity int NOT NULL,
            price_cents int NOT NULL,
            PRIMARY KEY (import_id, line)
        );
        CREATE TABLE stock_levels (
            sku text PRIMARY KEY,
            quantity int NOT NULL CHECK (quantity >= 0),
            price_cents int NOT NULL
        );
        CREATE TABLE stock_movements (sku text NOT NULL, change int NOT NULL, import_id uuid NOT NULL);
        CREATE TABLE stock_notes (id {identity}, sku text NOT NULL, text text NOT NULL);
        CREATE TABLE stock_tickets (id {identity});
        CREATE TABLE stock_prices (sku text PRIMARY KEY, "PriceCents" int NOT NULL);
        CREATE TABLE stock_counts (sku text PRIMARY KEY, counted int NOT NULL, version int NOT NULL);
        CREATE TABLE tenant_stock_levels (sku text PRIMARY KEY, tenant_id uuid NOT NULL, quantity int NOT NULL);
        """;

    protected static readonly string TenantA = Guid.CreateVersion7().ToString();
    protected static readonly string TenantB = Guid.CreateVersion7().ToString();

    /// <summary>The tables with the database's own type of a key it assigns.</summary>
    internal static string Schema(string identity) => SchemaTemplate.Replace("{identity}", identity, StringComparison.Ordinal);

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract bool IsAvailable { get; }

    protected abstract string SkipReason { get; }

    /// <summary>A session over the database whose statements run in <paramref name="tenant"/>.</summary>
    private protected abstract SqlSession NewSession(ITenantContext? tenant = null);

    protected void SkipUnlessAvailable() {
        Assert.SkipUnless(IsAvailable, SkipReason);
    }

    private protected SqlSession As(string tenantId) {
        var context = new TenantContext(new NoTenantResolver());
        context.Scope(tenantId);
        return NewSession(context);
    }

    /// <summary>A sku no other test uses: the tables are shared by the tests of a class.</summary>
    protected static string Sku(string name) => name + "-" + Guid.CreateVersion7().ToString("N");

    protected static ImportLine[] Lines(Guid importId, int count, string prefix, int from = 0) {
        return [
            .. Enumerable.Range(from, count).Select(i => new ImportLine {
                ImportId = importId, Line = i, Sku = $"{prefix}{i:D6}", Quantity = i, PriceCents = 100 + i
            })
        ];
    }

    protected static IAsyncEnumerable<T> Stream<T>(IEnumerable<T> rows, Action<int>? onRow = null) {
        return ReadAsync(rows, onRow, Ct);
    }

    private static async IAsyncEnumerable<T> ReadAsync<T>(IEnumerable<T> rows, Action<int>? onRow,
        [EnumeratorCancellation] CancellationToken cancellationToken) {
        var read = 0;
        foreach (var row in rows) {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            onRow?.Invoke(++read);
            yield return row;
        }
    }

    // ---- The rows of a query are inserted by column name (FR-001 to FR-004) ---------------------------

    [Fact]
    public async Task InsertFrom_ColumnsInAnotherOrder_WithOneTheRecordLacks_AreStoredByName() {
        SkipUnlessAvailable();
        var sku = Sku("order");
        await using var session = NewSession();

        var written = await session.InsertFromAsync<StockLevel>(
            $"SELECT 250 AS price_cents, 'ignored' AS remark, 7 AS quantity, {sku} AS sku", Ct);

        written.Should().Be(1);
        (await session.FindAsync(StockLevel.ByKey(sku), Ct))
            .Should().Be(new StockLevel { Sku = sku, Quantity = 7, PriceCents = 250 });
    }

    [Fact]
    public async Task InsertFrom_AQueryWithoutAColumnTheRecordWrites_FailsWithTheDatabasesError() {
        SkipUnlessAvailable();
        var sku = Sku("missing");
        await using var session = NewSession();

        var insert = () => session.InsertFromAsync<StockLevel>($"SELECT {sku} AS sku, 1 AS quantity", Ct);

        await insert.Should().ThrowAsync<DbException>();
        (await session.FindAsync(StockLevel.ByKey(sku), Ct)).Should().BeNull();
    }

    [Fact]
    public async Task InsertFrom_AColumnTheDatabaseAssigns_IsNotTakenFromTheQuery() {
        SkipUnlessAvailable();
        var sku = Sku("generated");
        await using var session = NewSession();

        await session.InsertFromAsync<StockNote>($"SELECT -5 AS id, {sku} AS sku, 'n' AS text", Ct);

        var note = await session.QuerySingleOrDefaultAsync<StockNote>($"{StockNote.Select} WHERE sku = {sku}", Ct);
        note!.Id.Should().BePositive();
    }

    [Fact]
    public async Task InsertFrom_AQueryWithoutARow_AnswersZero() {
        SkipUnlessAvailable();
        await using var session = NewSession();

        (await session.InsertFromAsync<StockLevel>($"{StockLevel.Select} WHERE 1 = 0", Ct)).Should().Be(0);
        (await session.InsertFromReturningAsync<StockLevel>($"{StockLevel.Select} WHERE 1 = 0", Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task InsertFrom_AQuotedColumn_IsMatchedByItsName() {
        SkipUnlessAvailable();
        var sku = Sku("quoted");
        await using var session = NewSession();

        await session.InsertFromAsync<StockPrice>($"SELECT 42 AS \"PriceCents\", {sku} AS sku", Ct);

        (await session.FindAsync(StockPrice.ByKey(sku), Ct))!.PriceCents.Should().Be(42);
    }

    [Fact]
    public async Task InsertFrom_AQueryThatEndsInAComment_OrIsAWith_IsInserted() {
        SkipUnlessAvailable();
        var first = Sku("comment");
        var second = Sku("with");
        await using var session = NewSession();

        (await session.InsertFromAsync<StockLevel>(
            $"SELECT {first} AS sku, 1 AS quantity, 2 AS price_cents -- the last line", Ct)).Should().Be(1);
        (await session.InsertFromAsync<StockLevel>(
            $"WITH s AS (SELECT {second} AS sku) SELECT sku, 1 AS quantity, 2 AS price_cents FROM s ORDER BY sku LIMIT 1",
            Ct)).Should().Be(1);
    }

    // ---- Reading back (FR-008) ------------------------------------------------------------------------

    [Fact]
    public async Task InsertFromReturning_AnswersTheRowsAsStored() {
        SkipUnlessAvailable();
        var import = Guid.CreateVersion7();
        var prefix = Sku("returning");
        await using var session = NewSession();
        await session.InsertManyAsync(Lines(import, 3, prefix), Ct);

        var notes = await session.InsertFromReturningAsync<StockNote>(
            $"SELECT sku, 'from line' AS text FROM {ImportLine.Table} WHERE import_id = {import}", Ct);

        notes.Should().HaveCount(3).And.OnlyHaveUniqueItems(static note => note.Id);
        notes.Select(static note => note.Sku).Should().BeEquivalentTo(Lines(import, 3, prefix).Select(static line => line.Sku));
        notes.Should().OnlyContain(static note => note.Id > 0 && note.Text == "from line");
    }

    // ---- A conflict on the key (FR-005, FR-006) ---------------------------------------------------------

    [Fact]
    public async Task InsertMissingFrom_KeepsTheStoredRow_AndInsertsARepeatedKeyOnce() {
        SkipUnlessAvailable();
        var stored = new StockLevel { Sku = Sku("a"), Quantity = 1, PriceCents = 10 };
        var added = Sku("c");
        await using var session = NewSession();
        await session.InsertAsync(stored, Ct);

        var written = await session.InsertMissingFromAsync<StockLevel>(
            $"""
             SELECT {stored.Sku} AS sku, 5 AS quantity, 50 AS price_cents
             UNION ALL SELECT {added}, 6, 60
             UNION ALL SELECT {added}, 6, 60
             """, Ct);

        written.Should().Be(1);
        (await session.FindAsync(StockLevel.ByKey(stored.Sku), Ct)).Should().Be(stored);
        (await session.FindAsync(StockLevel.ByKey(added), Ct))!.Quantity.Should().Be(6);
    }

    [Fact]
    public async Task UpsertFrom_WritesTheStoredRow_AndInsertsTheNewOne() {
        SkipUnlessAvailable();
        var stored = new StockLevel { Sku = Sku("a"), Quantity = 1, PriceCents = 10 };
        var added = Sku("b");
        await using var session = NewSession();
        await session.InsertAsync(stored, Ct);

        var written = await session.UpsertFromAsync<StockLevel>(
            $"SELECT {stored.Sku} AS sku, 5 AS quantity, 50 AS price_cents UNION ALL SELECT {added}, 6, 60", Ct);

        written.Should().Be(2);
        (await session.FindAsync(StockLevel.ByKey(stored.Sku), Ct))
            .Should().Be(stored with { Quantity = 5, PriceCents = 50 });
        (await session.FindAsync(StockLevel.ByKey(added), Ct))!.PriceCents.Should().Be(60);
    }

    [Fact]
    public async Task InsertFrom_InsideAUnitOfWork_GoesWithItsRollback() {
        SkipUnlessAvailable();
        var sku = Sku("rolled");
        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using (await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct))
            (await session.InsertFromAsync<StockLevel>($"SELECT {sku} AS sku, 1 AS quantity, 1 AS price_cents", Ct))
                .Should().Be(1);

        (await session.FindAsync(StockLevel.ByKey(sku), Ct)).Should().BeNull();
    }

    // ---- The current tenant (FR-014 to FR-016) ----------------------------------------------------------

    [Fact]
    public async Task InsertFrom_ATenantScopedRecord_IsWrittenInTheCurrentTenant_WhateverTheQueryAnswers() {
        SkipUnlessAvailable();
        var unset = Sku("unset");
        var foreign = Sku("foreign");
        await using var session = As(TenantA);

        await session.InsertFromAsync<TenantStockLevel>($"SELECT {unset} AS sku, {1} AS quantity", Ct);
        var returned = await session.InsertFromReturningAsync<TenantStockLevel>(
            $"SELECT {foreign} AS sku, {2} AS quantity, {Guid.Parse(TenantB)} AS tenant_id", Ct);

        returned.Should().ContainSingle().Which.TenantId.Should().Be(Guid.Parse(TenantA));
        (await session.FindAsync(TenantStockLevel.ByKey(unset), Ct))!.TenantId.Should().Be(Guid.Parse(TenantA));
    }

    [Fact]
    public async Task TheConflictCalls_LeaveTheRowOfAnotherTenantAsItIs() {
        SkipUnlessAvailable();
        var sku = Sku("shared");
        await using (var b = As(TenantB))
            await b.InsertAsync(new TenantStockLevel { Sku = sku, Quantity = 1 }, Ct);

        await using (var a = As(TenantA)) {
            (await a.UpsertFromAsync<TenantStockLevel>($"SELECT {sku} AS sku, {9} AS quantity", Ct)).Should().Be(0);
            (await a.InsertMissingFromAsync<TenantStockLevel>($"SELECT {sku} AS sku, {9} AS quantity", Ct)).Should().Be(0);
        }

        await using var reader = As(TenantB);
        (await reader.FindAsync(TenantStockLevel.ByKey(sku), Ct))!.Quantity.Should().Be(1);
        (await reader.UpsertFromAsync<TenantStockLevel>($"SELECT {sku} AS sku, {3} AS quantity", Ct)).Should().Be(1);
        (await reader.FindAsync(TenantStockLevel.ByKey(sku), Ct))!.Quantity.Should().Be(3);
    }

    // ---- The copy-in of a stream (FR-019 to FR-025) -------------------------------------------------------

    [Theory]
    [InlineData(1)]
    [InlineData(SqlWriteExtensions.ArrayChunkRows)]
    [InlineData(SqlWriteExtensions.ArrayChunkRows + 1)]
    public async Task CopyIn_OfAStream_WritesEveryRow(int count) {
        SkipUnlessAvailable();
        var import = Guid.CreateVersion7();
        await using var session = NewSession();

        (await session.CopyInAsync(Stream(Lines(import, count, "s")), Ct)).Should().Be(count);

        (await CountAsync(session, import)).Should().Be(count);
        var last = await session.FindAsync(ImportLine.ByKey(import, count - 1), Ct);
        last.Should().Be(Lines(import, 1, "s", count - 1)[0]);
    }

    [Fact]
    public async Task CopyIn_OfAStreamThatThrows_ThrowsItsException_StoresNoRow_AndTheSessionGoesOn() {
        SkipUnlessAvailable();
        var import = Guid.CreateVersion7();
        var failure = new InvalidOperationException("The client disconnected.");
        await using var session = NewSession();

        var copy = () => session.CopyInAsync(Stream(Lines(import, 2_000, "t"), read => {
            if (read == 1_001) throw failure;
        }), Ct);

        (await copy.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        (await CountAsync(session, import)).Should().Be(0);
    }

    [Fact]
    public async Task CopyIn_OfAStream_InsideAUnitOfWork_GoesWithItsRollback() {
        SkipUnlessAvailable();
        var import = Guid.CreateVersion7();
        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using (await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            (await session.CopyInAsync(Stream(Lines(import, 10, "u")), Ct)).Should().Be(10);
            (await CountAsync(session, import)).Should().Be(10);
        }

        (await CountAsync(session, import)).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CopyIn_OfAStream_Cancelled_Throws_AndStoresNoRow(bool streamObservesTheToken) {
        SkipUnlessAvailable();
        var import = Guid.CreateVersion7();
        await using var session = NewSession();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        void CancelAfterSome(int read) {
            if (read == 500) cancellation.Cancel();
        }

        var rows = Lines(import, 20_000, "c");
        var stream = streamObservesTheToken
            ? Stream(rows, CancelAfterSome)
            : new TokenBlindStream<ImportLine>(rows, CancelAfterSome);
        var copy = () => session.CopyInAsync(stream, cancellation.Token);

        await copy.Should().ThrowAsync<OperationCanceledException>();
        (await CountAsync(session, import)).Should().Be(0);
    }

    [Fact]
    public async Task CopyIn_OfAStream_StampsTheTenant_AndARowOfAnotherAbortsTheCopy() {
        SkipUnlessAvailable();
        var first = Sku("first");
        var second = Sku("second");
        await using var session = As(TenantA);

        (await session.CopyInAsync(Stream([new TenantStockLevel { Sku = first, Quantity = 1 }]), Ct)).Should().Be(1);
        var copy = () => session.CopyInAsync(Stream([
            new TenantStockLevel { Sku = second, Quantity = 1 },
            new TenantStockLevel { Sku = Sku("other"), Quantity = 1, TenantId = Guid.Parse(TenantB) }
        ]), Ct);

        await copy.Should().ThrowAsync<TenantScopeViolationException>();
        (await session.FindAsync(TenantStockLevel.ByKey(first), Ct))!.TenantId.Should().Be(Guid.Parse(TenantA));
        (await session.FindAsync(TenantStockLevel.ByKey(second), Ct)).Should().BeNull();
    }

    private protected static async Task<long> CountAsync(ISqlSession session, Guid import) {
        return await session.QueryValueAsync<long>($"SELECT count(*) FROM {ImportLine.Table} WHERE import_id = {import}", Ct);
    }

    /// <summary>A stream that takes no notice of its token, as a careless producer does.</summary>
    private sealed class TokenBlindStream<T>(IEnumerable<T> rows, Action<int> onRow) : IAsyncEnumerable<T> {
        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default) {
            return Stream(rows, onRow).GetAsyncEnumerator(CancellationToken.None);
        }
    }

    private sealed class NoTenantResolver : ITenantResolver {
        public string? Resolve() => null;
    }
}
