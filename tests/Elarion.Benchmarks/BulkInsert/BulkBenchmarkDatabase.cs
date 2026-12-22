using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using PhenX.EntityFrameworkCore.BulkInsert.PostgreSql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.BulkInsert;

// What the bulk benchmarks share: the PostgreSQL container (postgres:17-alpine with Testcontainers' defaults; requires
// a Docker-compatible runtime), the context and its two entities (an 8-column row whose key the application assigns,
// and the same row with a key the database generates), the rows, the table resets an iteration setup runs outside the
// measurement, and the hand-written statements that are the floors: a typed NpgsqlBinaryImporter loop for the insert
// and an INSERT … SELECT FROM unnest(…) ON CONFLICT … DO UPDATE for the upsert.
internal static class BulkBenchmarkDatabase {
    public const string Image = "postgres:17-alpine";

    private const string Columns =
        "\"Name\", \"Description\", \"Quantity\", \"Sequence\", \"Price\", \"CreatedAt\", \"Active\"";

    private static readonly DateTimeOffset BaseInstant = new(2026, 7, 11, 12, 0, 0, TimeSpan.Zero);

    public static PostgreSqlContainer Start() {
        var container = new PostgreSqlBuilder(Image).Build();
        container.StartAsync().GetAwaiter().GetResult();
        return container;
    }

    public static BenchDbContext CreateContext(string connectionString) {
        var builder = new DbContextOptionsBuilder<BenchDbContext>();
        // PhenX registers itself on the options; the other calls ignore it.
        builder.UseNpgsql(connectionString).UseBulkInsertPostgreSql();
        return new BenchDbContext(builder.Options);
    }

    // `count` rows numbered from `first`; `version` changes every value but the key's, so an upsert of version 2
    // over stored version-1 rows updates each of them.
    public static BenchRow[] CreateRows(int count, int first = 0) {
        return [.. Enumerable.Range(first, count).Select(i => NewRow(Guid.CreateVersion7(), i, version: 1))];
    }

    // The source of an upsert over `stored`: every stored row with new values, then as many new rows.
    public static BenchRow[] CreateUpsertSource(BenchRow[] stored, int count) {
        var updated = stored.Select((row, i) => NewRow(row.Id, i, version: 2));
        var inserted = CreateRows(count - stored.Length, first: stored.Length);
        return [.. updated, .. inserted];
    }

    public static BenchSerialRow[] CreateSerialRows(int count) {
        return [
            .. CreateRows(count).Select(row => new BenchSerialRow {
                Name = row.Name,
                Description = row.Description,
                Quantity = row.Quantity,
                Sequence = row.Sequence,
                Price = row.Price,
                CreatedAt = row.CreatedAt,
                Active = row.Active
            })
        ];
    }

    // Empties both tables (and restarts the generated keys), then stores `seed` with a plain COPY: the state every
    // iteration of a benchmark starts from.
    public static void Reset(string connectionString, BenchRow[]? seed = null) {
        using var connection = new NpgsqlConnection(connectionString);
        connection.Open();
        using (var command = new NpgsqlCommand("TRUNCATE TABLE bench_rows, bench_serial_rows RESTART IDENTITY",
                   connection))
            command.ExecuteNonQuery();

        if (seed is not { Length: > 0 }) return;

        using var importer = connection.BeginBinaryImport(
            $"""COPY bench_rows ("Id", {Columns}) FROM STDIN (FORMAT BINARY)""");
        foreach (var row in seed) {
            importer.StartRow();
            importer.Write(row.Id, NpgsqlDbType.Uuid);
            importer.Write(row.Name, NpgsqlDbType.Text);
            if (row.Description is null) importer.WriteNull();
            else importer.Write(row.Description, NpgsqlDbType.Text);
            importer.Write(row.Quantity, NpgsqlDbType.Integer);
            importer.Write(row.Sequence, NpgsqlDbType.Bigint);
            importer.Write(row.Price, NpgsqlDbType.Numeric);
            importer.Write(row.CreatedAt, NpgsqlDbType.TimestampTz);
            importer.Write(row.Active, NpgsqlDbType.Boolean);
        }

        importer.Complete();
    }

    // The insert's floor: hand-written typed writes, no EF metadata in the loop, on the context's connection (the
    // pool of the context's data source), as an EF Core application writes it.
    public static async Task<ulong> CopyByHandAsync(DbContext context, BenchRow[] rows) {
        await context.Database.OpenConnectionAsync();
        try {
            return await CopyAsync((NpgsqlConnection)context.Database.GetDbConnection(), rows);
        }
        finally {
            await context.Database.CloseConnectionAsync();
        }
    }

    private static async Task<ulong> CopyAsync(NpgsqlConnection connection, BenchRow[] rows) {
        await using var importer = await connection.BeginBinaryImportAsync(
            $"""COPY bench_rows ("Id", {Columns}) FROM STDIN (FORMAT BINARY)""");
        foreach (var row in rows) {
            await importer.StartRowAsync();
            await importer.WriteAsync(row.Id, NpgsqlDbType.Uuid);
            await importer.WriteAsync(row.Name, NpgsqlDbType.Text);
            if (row.Description is null)
                await importer.WriteNullAsync();
            else
                await importer.WriteAsync(row.Description, NpgsqlDbType.Text);

            await importer.WriteAsync(row.Quantity, NpgsqlDbType.Integer);
            await importer.WriteAsync(row.Sequence, NpgsqlDbType.Bigint);
            await importer.WriteAsync(row.Price, NpgsqlDbType.Numeric);
            await importer.WriteAsync(row.CreatedAt, NpgsqlDbType.TimestampTz);
            await importer.WriteAsync(row.Active, NpgsqlDbType.Boolean);
        }

        return await importer.CompleteAsync();
    }

    // The upsert's floor: one statement over one typed array per column, as an application writes it by hand (no
    // ORDER BY: the bulk verb's key order, which keeps two concurrent upserts from deadlocking, is extra work).
    public static async Task<int> UpsertByHandAsync(DbContext context, BenchRow[] rows) {
        var ids = new Guid[rows.Length];
        var names = new string[rows.Length];
        var descriptions = new string?[rows.Length];
        var quantities = new int[rows.Length];
        var sequences = new long[rows.Length];
        var prices = new decimal[rows.Length];
        var createdAts = new DateTimeOffset[rows.Length];
        var actives = new bool[rows.Length];
        for (var i = 0; i < rows.Length; i++) {
            var row = rows[i];
            ids[i] = row.Id;
            names[i] = row.Name;
            descriptions[i] = row.Description;
            quantities[i] = row.Quantity;
            sequences[i] = row.Sequence;
            prices[i] = row.Price;
            createdAts[i] = row.CreatedAt;
            actives[i] = row.Active;
        }

        await context.Database.OpenConnectionAsync();
        try {
            return await UpsertAsync((NpgsqlConnection)context.Database.GetDbConnection(), ids, names, descriptions,
                quantities, sequences, prices, createdAts, actives);
        }
        finally {
            await context.Database.CloseConnectionAsync();
        }
    }

    private static async Task<int> UpsertAsync(
        NpgsqlConnection connection,
        Guid[] ids,
        string[] names,
        string?[] descriptions,
        int[] quantities,
        long[] sequences,
        decimal[] prices,
        DateTimeOffset[] createdAts,
        bool[] actives) {
        await using var command = new NpgsqlCommand(
            $"""
             INSERT INTO bench_rows ("Id", {Columns}) SELECT * FROM unnest($1, $2, $3, $4, $5, $6, $7, $8)
             ON CONFLICT ("Id") DO UPDATE SET "Name" = EXCLUDED."Name", "Description" = EXCLUDED."Description",
             "Quantity" = EXCLUDED."Quantity", "Sequence" = EXCLUDED."Sequence", "Price" = EXCLUDED."Price",
             "CreatedAt" = EXCLUDED."CreatedAt", "Active" = EXCLUDED."Active"
             """, connection) {
            Parameters = {
                new NpgsqlParameter<Guid[]> { TypedValue = ids },
                new NpgsqlParameter<string[]> { TypedValue = names },
                new NpgsqlParameter<string?[]> { TypedValue = descriptions },
                new NpgsqlParameter<int[]> { TypedValue = quantities },
                new NpgsqlParameter<long[]> { TypedValue = sequences },
                new NpgsqlParameter<decimal[]> { TypedValue = prices },
                new NpgsqlParameter<DateTimeOffset[]> { TypedValue = createdAts },
                new NpgsqlParameter<bool[]> { TypedValue = actives }
            }
        };
        return await command.ExecuteNonQueryAsync();
    }

    private static BenchRow NewRow(Guid id, int i, int version) {
        return new BenchRow {
            Id = id,
            Name = version == 1 ? $"row-{i}" : $"row-{i}-v{version}",
            Description = i % 3 == 0 ? null : $"description of row {i} with some payload text, version {version}",
            Quantity = i + version - 1,
            Sequence = i * 37L + version - 1,
            Price = 10.25m + i % 1000 + version - 1,
            CreatedAt = BaseInstant.AddSeconds(i + version - 1),
            Active = (i + version) % 2 == 1
        };
    }
}

public sealed class BenchDbContext(DbContextOptions<BenchDbContext> options) : DbContext(options) {
    public DbSet<BenchRow> Rows => Set<BenchRow>();

    public DbSet<BenchSerialRow> SerialRows => Set<BenchSerialRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<BenchRow>(builder => {
            builder.ToTable("bench_rows");
            builder.HasKey(row => row.Id);
            builder.Property(row => row.Id).ValueGeneratedNever();
            builder.Property(row => row.Price).HasPrecision(18, 2);
        });
        modelBuilder.Entity<BenchSerialRow>(builder => {
            builder.ToTable("bench_serial_rows");
            builder.HasKey(row => row.Id);
            builder.Property(row => row.Id).UseIdentityByDefaultColumn();
            builder.Property(row => row.Price).HasPrecision(18, 2);
        });
    }
}

public sealed class BenchRow {
    public Guid Id { get; set; }

    public string Name { get; set; } = "";

    public string? Description { get; set; }

    public int Quantity { get; set; }

    public long Sequence { get; set; }

    public decimal Price { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public bool Active { get; set; }
}

// The same row with a key the database generates: an insert's read-back of it is the MERGE form.
public sealed class BenchSerialRow {
    public long Id { get; set; }

    public string Name { get; set; } = "";

    public string? Description { get; set; }

    public int Quantity { get; set; }

    public long Sequence { get; set; }

    public decimal Price { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public bool Active { get; set; }
}
