using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Paging;
using Elarion.MultiTenancy;
using Elarion.Sql;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.SqlMapping;

// Rows per tenant (spec 0042, SC-002) on real PostgreSQL (Testcontainers; requires a Docker-compatible runtime): the find
// by key and a keyset page of a tenant-scoped record against the same statements of an unscoped one over the same rows.
// The scoped find adds the tenant predicate and its bound parameter; the scoped page names the tenant in its filter, as a
// handler writes it. The gate: within 10 % in time.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*SqlTenantRows*"
[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class PostgreSqlSqlTenantRowsBenchmarks {
    private const int Size = 20;

    private static readonly SqlSortMap<BenchTenantRow> ScopedSort = SqlSortMap<BenchTenantRow>
        .CreateBuilder("name", BenchTenantRow.SortBy.Name).ThenBy(BenchTenantRow.SortBy.Id).Build();

    private static readonly SqlSortMap<BenchUnscopedRow> UnscopedSort = SqlSortMap<BenchUnscopedRow>
        .CreateBuilder("name", BenchUnscopedRow.SortBy.Name).ThenBy(BenchUnscopedRow.SortBy.Id).Build();

    private PostgreSqlContainer _container = null!;
    private NpgsqlConnection _connection = null!;
    private ISqlSession _db = null!;
    private ISqlSession _scoped = null!;
    private Guid _tenant;
    private Guid _id;
    private KeysetPageRequest _page = null!;

    [GlobalSetup]
    public void Setup() {
        _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        _container.StartAsync().GetAwaiter().GetResult();

        _connection = new NpgsqlConnection(_container.GetConnectionString());
        _connection.Open();
        using (var create = new NpgsqlCommand(
                   """
                   CREATE TABLE tenant_rows (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, name text NOT NULL);
                   CREATE INDEX tenant_rows_name ON tenant_rows (tenant_id, name, id);
                   CREATE TABLE unscoped_rows (id uuid PRIMARY KEY, tenant_id uuid NOT NULL, name text NOT NULL);
                   CREATE INDEX unscoped_rows_name ON unscoped_rows (name, id);
                   """, _connection)) {
            create.ExecuteNonQuery();
        }

        // Ten tenants of a thousand rows each; the unscoped table holds one tenant's thousand.
        var tenants = Enumerable.Range(0, 10).Select(static _ => Guid.CreateVersion7()).ToArray();
        _tenant = tenants[3];
        var system = new TenantContext(new NoTenantResolver());
        system.SystemScope();
        var seed = _connection.AsSqlSession(tenant: system);
        foreach (var tenant in tenants)
            seed.CopyInAsync(Enumerable.Range(0, 1_000).Select(i => new BenchTenantRow {
                Id = Guid.CreateVersion7(), TenantId = tenant, Name = "row " + i
            })).GetAwaiter().GetResult();
        _db = _connection.AsSqlSession();
        _db.CopyInAsync(Enumerable.Range(0, 1_000).Select(i => new BenchUnscopedRow {
            Id = Guid.CreateVersion7(), TenantId = _tenant, Name = "row " + i
        })).GetAwaiter().GetResult();
        using (var analyze = new NpgsqlCommand("ANALYZE tenant_rows; ANALYZE unscoped_rows", _connection))
            analyze.ExecuteNonQuery();

        var inTenant = new TenantContext(new NoTenantResolver());
        inTenant.Scope(_tenant.ToString());
        _scoped = _connection.AsSqlSession(tenant: inTenant);
        _id = _scoped.QueryFirstOrDefaultAsync<BenchTenantRow>(
                $"{BenchTenantRow.Select} WHERE tenant_id = {_tenant} AND name = 'row 500'").GetAwaiter().GetResult()!.Id;
        _page = new KeysetPageRequest { Size = Size };
    }

    [GlobalCleanup]
    public void Cleanup() {
        _connection.Dispose();
        _container.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Find")]
    public async Task<BenchUnscopedRow?> FindUnscoped() {
        return await _db.FindAsync(BenchUnscopedRow.ByKey(_id));
    }

    [Benchmark]
    [BenchmarkCategory("Find")]
    public async Task<BenchTenantRow?> FindScoped() {
        return await _scoped.FindAsync(BenchTenantRow.ByKey(_id));
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Page")]
    public async Task<Page<BenchUnscopedRow>> PageUnscoped() {
        return await _db.QueryKeysetPageAsync<BenchUnscopedRow>($"{BenchUnscopedRow.Select}", _page, UnscopedSort);
    }

    [Benchmark]
    [BenchmarkCategory("Page")]
    public async Task<Page<BenchTenantRow>> PageScoped() {
        return await _scoped.QueryKeysetPageAsync<BenchTenantRow>(
            $"{BenchTenantRow.Select} WHERE tenant_id = {_scoped.TenantId<Guid>()}", _page, ScopedSort);
    }

    private sealed class NoTenantResolver : ITenantResolver {
        public string? Resolve() => null;
    }
}

/// <summary>The tenant-scoped row of the tenant rows benchmarks.</summary>
[SqlRecord("tenant_rows")]
[SqlTenantScoped]
public sealed partial record BenchTenantRow {
    [SqlKey] public required Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public required string Name { get; init; }
}

/// <summary>The same row, unscoped.</summary>
[SqlRecord("unscoped_rows")]
public sealed partial record BenchUnscopedRow {
    [SqlKey] public required Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public required string Name { get; init; }
}
