using AwesomeAssertions;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>The acceptance scenarios of spec 0017 on SQLite (in-process, a database file per test).</summary>
public sealed class SqliteSqlMappedTypesTests : SqlMappedTypesTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_types_" + Guid.CreateVersion7().ToString("N") + ".db");

    public SqliteSqlMappedTypesTests() {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            PRAGMA journal_mode = WAL;

            CREATE TABLE typed_orders (
                id TEXT PRIMARY KEY,
                customer TEXT NOT NULL,
                referred_by TEXT NULL,
                status TEXT NOT NULL,
                previous_status TEXT NULL,
                flags INTEGER NOT NULL,
                priority INTEGER NOT NULL,
                escalation TEXT NULL,
                code TEXT NOT NULL,
                total_amount TEXT NOT NULL,
                total_currency TEXT NOT NULL,
                discount_amount TEXT NULL,
                discount_currency TEXT NULL,
                ship_street TEXT NULL,
                ship_city TEXT NULL,
                ship_postcode TEXT NULL,
                due_on TEXT NOT NULL,
                delivered_on TEXT NULL,
                cut_off TEXT NOT NULL,
                picked_at TEXT NULL,
                placed_at TEXT NOT NULL,
                paid_at TEXT NULL,
                note TEXT NULL,
                version INTEGER NOT NULL
            );

            CREATE TABLE typed_status_owners (
                status TEXT PRIMARY KEY,
                owner TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    private string ConnectionString =>
        new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;

    protected override bool IsAvailable => true;

    protected override string SkipReason => "";

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(new SqliteDataSource(ConnectionString)));
    }

    [Fact]
    public async Task Insert_InstantWithAnOffset_StoresUtcText_ThatOrdersAsTheInstants() {
        var early = new DateTimeOffset(2026, 7, 1, 10, 0, 0, TimeSpan.FromHours(2)); // 08:00 UTC
        var late = new DateTimeOffset(2026, 7, 1, 9, 0, 0, TimeSpan.Zero); // 09:00 UTC, the earlier local text
        await using var session = NewSession();
        var first = await session.InsertAsync(SparseOrder() with { PlacedAt = early }, Ct);
        var second = await session.InsertAsync(SparseOrder() with { PlacedAt = late }, Ct);
        TypedOrderId[] ids = [first.Id, second.Id];

        var text = await session.ExecuteScalarAsync<string>(
            $"SELECT placed_at FROM typed_orders WHERE id = {first.Id}", Ct);
        var ordered = await session.QueryAsync<TypedOrder>(
            $"SELECT * FROM typed_orders WHERE id IN {ids} ORDER BY placed_at", Ct);

        text.Should().EndWith("+00:00");
        ordered.Select(static order => order.Id).Should().Equal(first.Id, second.Id);
    }

    public void Dispose() {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(_path + suffix))
                File.Delete(_path + suffix);
    }
}
