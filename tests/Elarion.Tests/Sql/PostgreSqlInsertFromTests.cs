using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>Docker-gated PostgreSQL fixture for spec 0091: creates the tables of its records once.</summary>
public sealed class PostgreSqlInsertFromFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;
    private NpgsqlDataSource? _dataSource;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public NpgsqlDataSource DataSource => _dataSource ?? throw new InvalidOperationException("Fixture unavailable.");

    public async ValueTask InitializeAsync() {
        try {
            var container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
            _container = container;
            _dataSource = NpgsqlDataSource.Create(container.GetConnectionString());
            await using var command = _dataSource.CreateCommand(
                SqlInsertFromTests.Schema("bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY"));
            await command.ExecuteNonQueryAsync();
            IsAvailable = true;
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }
}

/// <summary>
/// Spec 0091 on PostgreSQL: the shared scenarios, PostgreSQL's own errors, the copy of a stream that is not held, the read
/// in batches, and an import from the upload to the published rows.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlInsertFromTests(PostgreSqlInsertFromFixture fixture)
    : SqlInsertFromTests, IClassFixture<PostgreSqlInsertFromFixture> {
    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    private protected override SqlSession NewSession(ITenantContext? tenant = null) {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource), tenant: tenant);
    }

    // ---- The database's errors (FR-003, FR-004, FR-007, FR-012) --------------------------------------------

    [Fact]
    public async Task InsertFrom_AValueTheColumnIsNotAssigned_IsRefused_NotConverted() {
        SkipUnlessAvailable();
        await using var session = NewSession();

        await RefusedAsync("42804", () => session.InsertFromAsync<StockLevel>(
            $"SELECT {Sku("text")} AS sku, 1 AS quantity, CAST('5' AS text) AS price_cents", Ct));
        await RefusedAsync("42703", () => session.InsertFromAsync<StockLevel>(
            $"SELECT {Sku("missing")} AS sku, 1 AS quantity", Ct));
    }

    [Fact]
    public async Task UpsertFrom_AKeyTheQueryAnswersTwice_IsRefused() {
        SkipUnlessAvailable();
        var sku = Sku("twice");
        await using var session = NewSession();

        await RefusedAsync("21000", () => session.UpsertFromAsync<StockLevel>(
            $"SELECT {sku} AS sku, 1 AS quantity, 1 AS price_cents UNION ALL SELECT {sku}, 2, 2", Ct));

        (await session.FindAsync(StockLevel.ByKey(sku), Ct)).Should().BeNull();
    }

    [Fact]
    public async Task InsertFrom_AStatementThatModifiesData_IsRefused_AndChangesNothing() {
        SkipUnlessAvailable();
        var import = Guid.CreateVersion7();
        await using var session = NewSession();
        await session.InsertManyAsync(Lines(import, 2, Sku("dml")), Ct);

        await RefusedAsync("42601", () => session.InsertFromAsync<StockLevel>(
            $"DELETE FROM import_lines WHERE import_id = {import} RETURNING sku, quantity, price_cents", Ct));
        await RefusedAsync("0A000", () => session.InsertFromAsync<StockLevel>(
            $"""
             WITH moved AS (DELETE FROM import_lines WHERE import_id = {import} RETURNING sku, quantity, price_cents)
             SELECT * FROM moved
             """, Ct));

        (await CountAsync(session, import)).Should().Be(2);
    }

    [Fact]
    public async Task InsertFrom_ARecordOfAssignedColumnsOnly_InsertsARowPerRowOfTheQuery() {
        SkipUnlessAvailable();
        await using var session = NewSession();

        (await session.InsertFromReturningAsync<StockTicket>($"SELECT g AS id FROM generate_series(1, 3) AS g", Ct))
            .Should().HaveCount(3).And.OnlyHaveUniqueItems();
    }

    // The planner sees through the derived table: the wrapped statement runs the plan the hand-written one runs.
    [Fact]
    public async Task InsertFrom_IsPlannedAsTheHandWrittenStatement() {
        SkipUnlessAvailable();
        await using var connection = await fixture.DataSource.OpenConnectionAsync(Ct);
        const string query = "SELECT sku, quantity, price_cents FROM import_lines WHERE line < 5";

        var wrapped = await PlanAsync(StockLevelSqlMapper.InsertFromPrefix + query + StockLevelSqlMapper.InsertFromSuffix);
        var written = await PlanAsync("INSERT INTO stock_levels (sku, quantity, price_cents) " + query);

        wrapped.Should().Equal(written);

        async Task<List<string>> PlanAsync(string sql) {
            await using var command = new NpgsqlCommand("EXPLAIN (COSTS OFF) " + sql, connection);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            var lines = new List<string>();
            while (await reader.ReadAsync(Ct)) lines.Add(reader.GetString(0));
            return lines;
        }
    }

    // ---- A stream is copied without being held (FR-020, SC-001) -----------------------------------------------

    [Fact]
    public async Task CopyIn_OfALongStream_HoldsNoneOfItsRows() {
        SkipUnlessAvailable();
        const int count = 200_000;
        var import = Guid.CreateVersion7();
        var alive = new List<WeakReference>();
        await using var session = NewSession();

        (await session.CopyInAsync(Rows(), Ct)).Should().Be(count);

        (await CountAsync(session, import)).Should().Be(count);
        // Sampled at the row 199,999: of the rows sampled before it, only the last few can still be referenced.
        alive.Should().HaveCount(count / 1_000).And.Subject.Count(static row => row.IsAlive).Should().BeLessThan(5);

        async IAsyncEnumerable<ImportLine> Rows() {
            for (var i = 0; i < count; i++) {
                if (i % 5_000 == 0) await Task.Yield();
                if (i == count - 1) {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                }

                yield return Row(i);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        ImportLine Row(int i) {
            var line = new ImportLine {
                ImportId = import, Line = i, Sku = new string('x', 100), Quantity = i, PriceCents = i
            };
            if (i % 1_000 == 0) alive.Add(new WeakReference(line));
            return line;
        }
    }

    // ---- A query is read in batches (FR-029 to FR-041) --------------------------------------------------------

    [Theory]
    [InlineData(0, 10, new int[0])]
    [InlineData(20, 10, new[] { 10, 10 })]
    [InlineData(25, 10, new[] { 10, 10, 5 })]
    [InlineData(3, 1, new[] { 1, 1, 1 })]
    public async Task QueryBatches_YieldsTheRowsTheValueSelects_AndNoEmptyBatch(int count, int size, int[] batches) {
        SkipUnlessAvailable();
        var import = await StoredAsync(count);
        await StoredAsync(5);
        await using var session = NewSession();
        await using var scope = await BeginAsync(session);

        var read = new List<IReadOnlyList<ImportLine>>();
        await foreach (var batch in session.QueryBatchesAsync<ImportLine>(
                           $"{ImportLine.Select} WHERE import_id = {import} ORDER BY line -- by line", size, Ct))
            read.Add(batch);

        read.Select(static batch => batch.Count).Should().Equal(batches);
        read.SelectMany(static batch => batch).Select(static line => line.Line).Should().Equal(Enumerable.Range(0, count));
        (await OpenCursorsAsync(session)).Should().Be(0);
    }

    [Fact]
    public async Task QueryBatches_TheBodyWritesOnTheSession_AndItsRowsAreNotReadBack() {
        SkipUnlessAvailable();
        var import = await StoredAsync(20);
        await using var session = NewSession();
        await using var scope = await BeginAsync(session);

        var read = 0;
        await foreach (var batch in session.QueryBatchesAsync<ImportLine>(
                           $"{ImportLine.Select} WHERE import_id = {import}", 8, Ct)) {
            read += batch.Count;
            await session.InsertFromAsync<ImportLine>(
                $"SELECT import_id, line + 1000 * {read} AS line, sku, quantity, price_cents FROM import_lines WHERE import_id = {import} AND line < 3",
                Ct);
        }

        read.Should().Be(20);
        (await CountAsync(session, import)).Should().Be(29);
    }

    [Fact]
    public async Task QueryBatches_LeftEarly_ClosesItsCursor_AndTheTransactionGoesOn() {
        SkipUnlessAvailable();
        var import = await StoredAsync(30);
        await using var session = NewSession();
        await using var scope = await BeginAsync(session);

        await foreach (var _ in session.QueryBatchesAsync<ImportLine>($"{ImportLine.Select} WHERE import_id = {import}", 10, Ct)) {
            (await OpenCursorsAsync(session)).Should().Be(1);
            break;
        }

        (await OpenCursorsAsync(session)).Should().Be(0);

        var body = async () => {
            await foreach (var _ in session.QueryBatchesAsync<ImportLine>($"{ImportLine.Select} WHERE import_id = {import}", 10, Ct))
                throw new InvalidDataException("mapping");
        };
        await body.Should().ThrowAsync<InvalidDataException>();
        (await OpenCursorsAsync(session)).Should().Be(0);
    }

    [Fact]
    public async Task QueryBatches_TwoAtOnce_EachYieldItsOwnRows() {
        SkipUnlessAvailable();
        var outer = await StoredAsync(6);
        var inner = await StoredAsync(5);
        await using var session = NewSession();
        await using var scope = await BeginAsync(session);

        var read = new List<(int Outer, int Inner)>();
        await foreach (var lines in session.QueryBatchesAsync<ImportLine>($"{ImportLine.Select} WHERE import_id = {outer}", 3, Ct)) {
            var count = 0;
            await foreach (var others in session.QueryBatchesAsync<ImportLine>($"{ImportLine.Select} WHERE import_id = {inner}", 2, Ct))
                count += others.Count(line => line.ImportId == inner);
            read.Add((lines.Count(line => line.ImportId == outer), count));
        }

        read.Should().Equal((3, 5), (3, 5));
    }

    [Fact]
    public async Task QueryBatches_AStatementTheBodyLeftAborted_ThrowsTheBodysException() {
        SkipUnlessAvailable();
        var import = await StoredAsync(10);
        await using var session = NewSession();
        await using var scope = await BeginAsync(session);

        // The failed statement aborts the transaction, so closing the cursor fails too: that must stay unseen.
        await RefusedAsync("22012", async () => {
            await foreach (var _ in session.QueryBatchesAsync<ImportLine>($"{ImportLine.Select} WHERE import_id = {import}", 5, Ct))
                await session.QueryValueAsync<int>($"SELECT 1 / 0", Ct);
        });
    }

    [Fact]
    public async Task QueryBatches_Cancelled_Throws() {
        SkipUnlessAvailable();
        var import = await StoredAsync(10);
        await using var session = NewSession();
        await using var scope = await BeginAsync(session);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var read = async () => {
            await foreach (var _ in session.QueryBatchesAsync<ImportLine>(
                               $"{ImportLine.Select} WHERE import_id = {import}", 5, cancellation.Token))
                await cancellation.CancelAsync();
        };

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task QueryBatches_InAnAmbientTransaction_Runs() {
        SkipUnlessAvailable();
        var import = await StoredAsync(3);
        using var ambient = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        await using var session = NewSession();

        var read = 0;
        await foreach (var batch in session.QueryBatchesAsync<ImportLine>($"{ImportLine.Select} WHERE import_id = {import}", 2, Ct))
            read += batch.Count;

        read.Should().Be(3);
        ambient.Complete();
    }

    // ---- An import, from the upload to the published rows --------------------------------------------------------

    [Fact]
    public async Task AnImport_CopiedInChunks_ResumedAfterAFailure_IsPublishedInOneTransaction() {
        SkipUnlessAvailable();
        const int count = 25_000;
        const int chunk = 10_000;
        var import = Guid.CreateVersion7();
        var prefix = Sku("import");
        var lines = Lines(import, count, prefix);
        await using var session = NewSession();
        var kept = new StockLevel { Sku = lines[7].Sku, Quantity = 999, PriceCents = 1 };
        await session.InsertAsync(kept, Ct);

        var upload = async () => await UploadAsync(Stream(lines, static read => {
            if (read == 22_000) throw new IOException("The client disconnected.");
        }));
        await upload.Should().ThrowAsync<IOException>();
        // The first two chunks stay: the import goes on after the highest stored line.
        var stored = await session.QueryValueAsync<int>($"SELECT max(line) FROM import_lines WHERE import_id = {import}", Ct);
        stored.Should().Be(2 * chunk - 1);
        await UploadAsync(Stream(lines.Skip(stored + 1)));

        IUnitOfWork unitOfWork = session;
        await using (var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            var added = await session.InsertMissingFromAsync<StockLevel>(
                $"SELECT sku, quantity, price_cents FROM {ImportLine.Table} WHERE import_id = {import}", Ct);
            added.Should().Be(count - 1);
            await scope.CommitAsync(Ct);
        }

        (await session.FindAsync(StockLevel.ByKey(kept.Sku), Ct)).Should().Be(kept);
        (await LevelsAsync(session, prefix)).Should().Be(count);

        async Task UploadAsync(IAsyncEnumerable<ImportLine> rows) {
            await foreach (var part in rows.Chunk(chunk).WithCancellation(Ct)) await session.CopyInAsync(part, Ct);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnImport_ReadInBatches_TransformedAndPublished_CommitsWhole_OrNotAtAll(bool mappingFails) {
        SkipUnlessAvailable();
        var prefix = Sku("transform");
        var import = await StoredAsync(25_000, prefix);
        await using var session = NewSession();

        var sizes = new List<int>();
        var publish = async () => {
            await using var scope = await BeginAsync(session);
            await foreach (var lines in session.QueryBatchesAsync<ImportLine>(
                               $"{ImportLine.Select} WHERE import_id = {import} ORDER BY line", cancellationToken: Ct)) {
                sizes.Add(lines.Count);
                await session.CopyInAsync(lines.Select(line => mappingFails && line.Line == 12_345
                    ? throw new InvalidDataException("line 12345")
                    : new StockMovement { Sku = line.Sku, Change = line.Quantity, ImportId = line.ImportId }), Ct);
            }

            await session.UpsertFromAsync<StockLevel>(
                $"SELECT sku, quantity, price_cents FROM {ImportLine.Table} WHERE import_id = {import}", Ct);
            await scope.CommitAsync(Ct);
        };

        if (mappingFails) await publish.Should().ThrowAsync<InvalidDataException>();
        else await publish();

        sizes.Should().Equal(mappingFails ? [10_000, 10_000] : [10_000, 10_000, 5_000]);
        (await session.QueryValueAsync<long>($"SELECT count(*) FROM stock_movements WHERE import_id = {import}", Ct))
            .Should().Be(mappingFails ? 0 : 25_000);
        (await LevelsAsync(session, prefix)).Should().Be(mappingFails ? 0 : 25_000);
    }

    [Fact]
    public async Task APublish_WithARowThatViolatesAConstraint_StoresNoRow() {
        SkipUnlessAvailable();
        var import = Guid.CreateVersion7();
        var prefix = Sku("check");
        await using var session = NewSession();
        await session.CopyInAsync(Lines(import, 100, prefix).Append(
            new ImportLine { ImportId = import, Line = 100, Sku = prefix, Quantity = -1, PriceCents = 1 }), Ct);

        await RefusedAsync("23514", () => session.InsertMissingFromAsync<StockLevel>(
            $"SELECT sku, quantity, price_cents FROM {ImportLine.Table} WHERE import_id = {import}", Ct));

        (await LevelsAsync(session, prefix)).Should().Be(0);
        (await CountAsync(session, import)).Should().Be(101);
    }

    private static async Task RefusedAsync(string sqlState, Func<Task> statement) {
        (await statement.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(sqlState);
    }

    private static ValueTask<IUnitOfWorkScope> BeginAsync(IUnitOfWork session) {
        return session.BeginAsync(UnitOfWorkOptions.Default, Ct);
    }

    private static async Task<long> OpenCursorsAsync(ISqlSession session) {
        return await session.QueryValueAsync<long>($"SELECT count(*) FROM pg_cursors WHERE name LIKE 'elarion_batches%'", Ct);
    }

    private static async Task<long> LevelsAsync(ISqlSession session, string prefix) {
        return await session.QueryValueAsync<long>($"SELECT count(*) FROM stock_levels WHERE sku LIKE {prefix + "%"}", Ct);
    }

    private async Task<Guid> StoredAsync(int count, string prefix = "b") {
        var import = Guid.CreateVersion7();
        await using var session = NewSession();
        await session.CopyInAsync(Lines(import, count, prefix), Ct);
        return import;
    }
}
