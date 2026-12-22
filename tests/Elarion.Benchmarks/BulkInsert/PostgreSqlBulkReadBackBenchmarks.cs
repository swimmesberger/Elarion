using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Elarion.EntityFrameworkCore.BulkOperations;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.BulkInsert;

// What read-back costs (spec 0090, FR-024 to FR-027), over the arrays and the staged mechanism, each against the same
// call without read-back: an insert whose key the database generates (the MERGE … RETURNING form), an insert whose
// key the application assigns (joined back on the key), and an upsert matched on the primary key with half of the
// rows stored (joined back on the match key). The direct copy cannot read back, so it is not a column here.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*PostgreSqlBulkReadBackBenchmarks*"
//
// The iteration setup empties both tables (restarting the generated keys) and, for the upserts, stores the first
// half again, outside the measurement; one iteration is one call.
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Monitoring, warmupCount: 10, iterationCount: 30, invocationCount: 1)]
public class PostgreSqlBulkReadBackBenchmarks {
    [Params(100, 1_000, 10_000)] public int Rows { get; set; }

    // Arrays or Staged; a string, since the mechanism is internal to the package.
    [Params("Arrays", "Staged")] public string Mechanism { get; set; } = "";

    private BulkWriteMechanism _mechanism;

    private PostgreSqlContainer _container = null!;
    private string _connectionString = "";
    private BenchDbContext _context = null!;
    private BenchSerialRow[] _serialRows = [];
    private BenchRow[] _rows = [];
    private BenchRow[] _stored = [];
    private BenchRow[] _upsertRows = [];

    [GlobalSetup]
    public void Setup() {
        _mechanism = Enum.Parse<BulkWriteMechanism>(Mechanism);
        _container = BulkBenchmarkDatabase.Start();
        _connectionString = _container.GetConnectionString();
        _context = BulkBenchmarkDatabase.CreateContext(_connectionString);
        _context.Database.EnsureCreated();
        _serialRows = BulkBenchmarkDatabase.CreateSerialRows(Rows);
        _rows = BulkBenchmarkDatabase.CreateRows(Rows);
        _stored = BulkBenchmarkDatabase.CreateRows(Rows / 2);
        _upsertRows = BulkBenchmarkDatabase.CreateUpsertSource(_stored, Rows);
    }

    [GlobalCleanup]
    public void Cleanup() {
        _context?.Dispose();
        _container?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [IterationSetup(Targets = [
        nameof(InsertGeneratedKey), nameof(InsertGeneratedKeyReadBack), nameof(InsertAssignedKey),
        nameof(InsertAssignedKeyReadBack)
    ])]
    public void ResetEmpty() {
        BulkBenchmarkDatabase.Reset(_connectionString);
    }

    [IterationSetup(Targets = [nameof(Upsert), nameof(UpsertReadBack)])]
    public void ResetHalfStored() {
        BulkBenchmarkDatabase.Reset(_connectionString, _stored);
    }

    [Benchmark]
    public async Task<long> InsertGeneratedKey() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, _mechanism);
        return await _context.SerialRows.ExecuteInsertAsync(_serialRows);
    }

    [Benchmark]
    public async Task<long> InsertGeneratedKeyReadBack() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, _mechanism);
        return await _context.SerialRows.ExecuteInsertReadBackAsync(_serialRows);
    }

    [Benchmark]
    public async Task<long> InsertAssignedKey() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, _mechanism);
        return await _context.Rows.ExecuteInsertAsync(_rows);
    }

    [Benchmark]
    public async Task<long> InsertAssignedKeyReadBack() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, _mechanism);
        return await _context.Rows.ExecuteInsertReadBackAsync(_rows);
    }

    [Benchmark]
    public async Task<long> Upsert() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, _mechanism);
        return await _context.Rows.ExecuteUpsertAsync(_upsertRows);
    }

    [Benchmark]
    public async Task<long> UpsertReadBack() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, _mechanism);
        return await _context.Rows.ExecuteUpsertReadBackAsync(_upsertRows);
    }
}
