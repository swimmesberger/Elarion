using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using EFCore.BulkExtensions;
using Elarion.EntityFrameworkCore.BulkOperations;
using LinqToDB.Data;
using LinqToDB.EntityFrameworkCore;
using PhenX.EntityFrameworkCore.BulkInsert.Extensions;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.BulkInsert;

// A plain bulk insert into real PostgreSQL (BulkBenchmarkDatabase), comparing Elarion's ExecuteInsertAsync as the call
// chooses its mechanism, and with each mechanism forced (the direct COPY with the row-level security check in front of
// it, one statement over arrays, staged through a temporary table), against the hand-written NpgsqlBinaryImporter loop
// (the floor, and SC-003 of spec 0090), change-tracked SaveChanges and the comparable bulk libraries.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*PostgreSqlBulkInsertBenchmarks*"
//
// Each measurement is one whole insert of `Rows` rows into an empty table: the iteration setup truncates it outside
// the measurement, and one iteration is one call (RunStrategy.Monitoring, invocationCount 1).
[MemoryDiagnoser]
[SimpleJob(RunStrategy.Monitoring, warmupCount: 10, iterationCount: 30, invocationCount: 1)]
public class PostgreSqlBulkInsertBenchmarks {
    [Params(100, 1_000, 10_000, 100_000)] public int Rows { get; set; }

    private PostgreSqlContainer _container = null!;
    private string _connectionString = "";
    private BenchDbContext _context = null!;
    private BenchRow[] _rows = [];

    [GlobalSetup]
    public void Setup() {
        _container = BulkBenchmarkDatabase.Start();
        _connectionString = _container.GetConnectionString();
        LinqToDBForEFTools.Initialize();
        _context = BulkBenchmarkDatabase.CreateContext(_connectionString);
        _context.Database.EnsureCreated();
        _rows = BulkBenchmarkDatabase.CreateRows(Rows);
    }

    [GlobalCleanup]
    public void Cleanup() {
        _context.Dispose();
        _container.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [IterationSetup]
    public void Reset() {
        BulkBenchmarkDatabase.Reset(_connectionString);
    }

    [Benchmark(Baseline = true)]
    public async Task<ulong> HandWrittenBinaryImporter() {
        return await BulkBenchmarkDatabase.CopyByHandAsync(_context, _rows);
    }

    [Benchmark]
    public async Task<long> ElarionExecuteInsert() {
        return await _context.Rows.ExecuteInsertAsync(_rows);
    }

    [Benchmark]
    public async Task<long> ElarionDirect() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, BulkWriteMechanism.Direct);
        return await _context.Rows.ExecuteInsertAsync(_rows);
    }

    [Benchmark]
    public async Task<long> ElarionArrays() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, BulkWriteMechanism.Arrays);
        return await _context.Rows.ExecuteInsertAsync(_rows);
    }

    [Benchmark]
    public async Task<long> ElarionStaged() {
        using var forced = BulkWriteExecutor.ForceMechanism(_context, BulkWriteMechanism.Staged);
        return await _context.Rows.ExecuteInsertAsync(_rows);
    }

    [Benchmark]
    public async Task<int> EfCoreSaveChanges() {
        // Change-tracked AddRange + SaveChanges on a fresh context, as an application without a bulk path writes it.
        await using var context = BulkBenchmarkDatabase.CreateContext(_connectionString);
        context.Rows.AddRange(_rows);
        return await context.SaveChangesAsync();
    }

    [Benchmark]
    public async Task BulkExtensionsMit() {
        await _context.BulkInsertAsync(_rows);
    }

    [Benchmark]
    public async Task<BulkCopyRowsCopied> Linq2DbBulkCopy() {
        return await _context.BulkCopyAsync(
            new BulkCopyOptions { BulkCopyType = LinqToDB.Data.BulkCopyType.ProviderSpecific }, _rows);
    }

    [Benchmark]
    public async Task PhenXBulkInsert() {
        await _context.Rows.ExecuteBulkInsertAsync(_rows);
    }
}
