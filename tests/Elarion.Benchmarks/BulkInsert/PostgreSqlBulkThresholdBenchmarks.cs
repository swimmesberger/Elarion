using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Elarion.EntityFrameworkCore.BulkOperations;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.BulkInsert;

// Where the arrays mechanism stops paying (BulkWriteExecutor.ArrayThreshold), around the candidates: for a plain insert
// the arrays against the direct COPY with its row-level security check in front, for an upsert (half of the rows
// stored) and for each read-back the arrays against staging.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*PostgreSqlBulkThresholdBenchmarks*"
//
// The iteration setup empties both tables (restarting the generated keys) and, for the upserts, stores the first half
// again, outside the measurement; one iteration is one call. More iterations than the other bulk benchmarks, since a
// call of a hundred rows takes well under a millisecond.
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Monitoring, warmupCount: 10, iterationCount: 40, invocationCount: 1)]
public class PostgreSqlBulkThresholdBenchmarks {
    [Params(100, 250, 500, 1_000, 2_000, 3_000, 4_000, 5_000)] public int Rows { get; set; }

    private PostgreSqlContainer _container = null!;
    private string _connectionString = "";
    private BenchDbContext _context = null!;
    private BenchSerialRow[] _serialRows = [];
    private BenchRow[] _rows = [];
    private BenchRow[] _stored = [];
    private BenchRow[] _upsertRows = [];

    [GlobalSetup]
    public void Setup() {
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
        _context.Dispose();
        _container.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [IterationSetup(Targets = [
        nameof(InsertArrays), nameof(InsertDirect), nameof(InsertReadBackArrays), nameof(InsertReadBackStaged),
        nameof(InsertGeneratedKeyReadBackArrays), nameof(InsertGeneratedKeyReadBackStaged)
    ])]
    public void ResetEmpty() {
        BulkBenchmarkDatabase.Reset(_connectionString);
    }

    [IterationSetup(Targets = [
        nameof(UpsertArrays), nameof(UpsertStaged), nameof(UpsertReadBackArrays), nameof(UpsertReadBackStaged)
    ])]
    public void ResetHalfStored() {
        BulkBenchmarkDatabase.Reset(_connectionString, _stored);
    }

    [Benchmark]
    public async Task<long> InsertArrays() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, BulkWriteMechanism.Arrays);
        return await _context.Rows.ExecuteInsertAsync(_rows);
    }

    [Benchmark]
    public async Task<long> InsertDirect() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, BulkWriteMechanism.Direct);
        return await _context.Rows.ExecuteInsertAsync(_rows);
    }

    [Benchmark]
    public async Task<long> UpsertArrays() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, BulkWriteMechanism.Arrays);
        return await _context.Rows.ExecuteUpsertAsync(_upsertRows);
    }

    [Benchmark]
    public async Task<long> UpsertStaged() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, BulkWriteMechanism.Staged);
        return await _context.Rows.ExecuteUpsertAsync(_upsertRows);
    }

    [Benchmark]
    public async Task<long> InsertReadBackArrays() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, BulkWriteMechanism.Arrays);
        return await _context.Rows.ExecuteInsertReadBackAsync(_rows);
    }

    [Benchmark]
    public async Task<long> InsertReadBackStaged() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, BulkWriteMechanism.Staged);
        return await _context.Rows.ExecuteInsertReadBackAsync(_rows);
    }

    [Benchmark]
    public async Task<long> InsertGeneratedKeyReadBackArrays() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, BulkWriteMechanism.Arrays);
        return await _context.SerialRows.ExecuteInsertReadBackAsync(_serialRows);
    }

    [Benchmark]
    public async Task<long> InsertGeneratedKeyReadBackStaged() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, BulkWriteMechanism.Staged);
        return await _context.SerialRows.ExecuteInsertReadBackAsync(_serialRows);
    }

    [Benchmark]
    public async Task<long> UpsertReadBackArrays() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, BulkWriteMechanism.Arrays);
        return await _context.Rows.ExecuteUpsertReadBackAsync(_upsertRows);
    }

    [Benchmark]
    public async Task<long> UpsertReadBackStaged() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, BulkWriteMechanism.Staged);
        return await _context.Rows.ExecuteUpsertReadBackAsync(_upsertRows);
    }
}
