using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using EFCore.BulkExtensions;
using Elarion.EntityFrameworkCore.BulkOperations;
using PhenX.EntityFrameworkCore.BulkInsert.Extensions;
using PhenX.EntityFrameworkCore.BulkInsert.Options;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.BulkInsert;

// An upsert matched on the primary key into real PostgreSQL (BulkBenchmarkDatabase), half of whose rows are stored:
// Elarion's ExecuteUpsertAsync as the call chooses its mechanism and with the arrays and the staged mechanism forced,
// against a hand-written INSERT … SELECT FROM unnest(…) ON CONFLICT … DO UPDATE (the floor), PhenX and
// EFCore.BulkExtensions.MIT. Every call updates each stored row (every value but the key changes) and inserts as
// many new ones. SC-004 of spec 0090 compares it with the baseline's staged upsert.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*PostgreSqlBulkUpsertBenchmarks*"
//
// The iteration setup empties the table and stores the first half again, outside the measurement, so every iteration
// does the same work; one iteration is one call.
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Monitoring, warmupCount: 10, iterationCount: 30, invocationCount: 1)]
public class PostgreSqlBulkUpsertBenchmarks {
    [Params(100, 1_000, 10_000, 100_000)] public int Rows { get; set; }

    private PostgreSqlContainer _container = null!;
    private string _connectionString = "";
    private BenchDbContext _context = null!;
    private BenchRow[] _stored = [];
    private BenchRow[] _rows = [];

    [GlobalSetup]
    public void Setup() {
        _container = BulkBenchmarkDatabase.Start();
        _connectionString = _container.GetConnectionString();
        _context = BulkBenchmarkDatabase.CreateContext(_connectionString);
        _context.Database.EnsureCreated();
        _stored = BulkBenchmarkDatabase.CreateRows(Rows / 2);
        _rows = BulkBenchmarkDatabase.CreateUpsertSource(_stored, Rows);
    }

    [GlobalCleanup]
    public void Cleanup() {
        _context.Dispose();
        _container.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [IterationSetup]
    public void Reset() {
        BulkBenchmarkDatabase.Reset(_connectionString, _stored);
    }

    [Benchmark(Baseline = true)]
    public async Task<int> HandWrittenUnnest() {
        return await BulkBenchmarkDatabase.UpsertByHandAsync(_context, _rows);
    }

    [Benchmark]
    public async Task<long> ElarionExecuteUpsert() {
        return await _context.Rows.ExecuteUpsertAsync(_rows);
    }

    [Benchmark]
    public async Task<long> ElarionArrays() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, BulkWriteMechanism.Arrays);
        return await _context.Rows.ExecuteUpsertAsync(_rows);
    }

    [Benchmark]
    public async Task<long> ElarionStaged() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, BulkWriteMechanism.Staged);
        return await _context.Rows.ExecuteUpsertAsync(_rows);
    }

    [Benchmark]
    public async Task BulkExtensionsMit() {
        await _context.BulkInsertOrUpdateAsync(_rows);
    }

    [Benchmark]
    public async Task PhenXUpsert() {
        await _context.Rows.ExecuteBulkInsertAsync(_rows, onConflict: new OnConflictOptions<BenchRow> {
            Match = row => new { row.Id },
            Update = (stored, incoming) => incoming
        });
    }
}
