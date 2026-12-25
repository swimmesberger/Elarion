using System.Data;
using System.Data.Common;
using AwesomeAssertions;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>The acceptance scenarios of spec 0043 on SQLite (in-process, a database file per test).</summary>
public sealed class SqliteDeclaredQueryTests : SqlDeclaredQueryTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_queries_" + Guid.CreateVersion7().ToString("N") + ".db");

    public SqliteDeclaredQueryTests() {
        SqliteKeyStatementsTests.CreateSchema(ConnectionString);
    }

    private string ConnectionString =>
        new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;

    protected override bool IsAvailable => true;

    protected override string SkipReason => "";

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(new SqliteDataSource(ConnectionString)));
    }

    [Fact]
    public async Task AFilteredCall_ReadsThroughTheIndex() {
        // Spec 0044: SQLite plans `(@customer IS NULL OR customer = @customer)` as a scan of the table whatever the
        // value; the variant of a filtered call searches the index.
        await using (var setup = new SqliteConnection(ConnectionString)) {
            await setup.OpenAsync(Ct);
            await using var index = setup.CreateCommand();
            index.CommandText = "CREATE INDEX key_orders_customer ON key_orders (customer)";
            await index.ExecuteNonQueryAsync(Ct);
        }

        var listener = new TextListener();
        await using (var session = NewSession())
        using (SqlCommandListeners.Add(listener))
            await session.RunAsync(KeyOrderSearches.Flat("someone", null), Ct);

        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(Ct);
        await using var explain = connection.CreateCommand();
        explain.CommandText = "EXPLAIN QUERY PLAN " + listener.Text;
        explain.Parameters.AddWithValue("@customer", "someone");
        var plan = new List<string>();
        await using (var reader = await explain.ExecuteReaderAsync(Ct))
            while (await reader.ReadAsync(Ct))
                plan.Add(reader.GetString(3));

        plan.Should().Contain(line => line.Contains("USING INDEX key_orders_customer", StringComparison.Ordinal),
            string.Join("\n", plan));
    }

    [Fact]
    public async Task AnArrayParameter_IsRefusedByName_WhateverItsValue_BeforeAnythingRuns() {
        // Spec 0102: SQLite has no array value.
        var listener = new TextListener();
        await using var session = NewSession();
        using (SqlCommandListeners.Add(listener)) {
            var some = () => session.RunAsync(KeyOrderArrayQueries.InArray([Guid.CreateVersion7()]), Ct);
            var none = () => session.RunAsync(KeyOrderArrayQueries.Search("someone", null), Ct);

            await some.Should().ThrowAsync<NotSupportedException>()
                .WithMessage("*'KeyOrderArrayQueries.InArray'*'ids'*Microsoft.Data.Sqlite*IN {ids}*");
            await none.Should().ThrowAsync<NotSupportedException>().WithMessage("*'statuses'*");
        }

        listener.Text.Should().NotContain("ANY(");
    }

    [Fact]
    public async Task AClosedConnection_IsOpenedForTheRun_AndClosedAgain() {
        await using (var session = NewSession())
            await session.RunAsync(KeyOrderSearches.Flat("someone", null), Ct);
        await using var connection = new SqliteConnection(ConnectionString);
        var db = connection.AsSqlSession();

        (await db.RunAsync(KeyOrderSearches.Flat("someone", null), Ct)).Should().BeEmpty();
        connection.State.Should().Be(ConnectionState.Closed);

        var refused = () => db.RunAsync(KeyOrderArrayQueries.InArray([]), Ct);
        await refused.Should().ThrowAsync<NotSupportedException>();
        connection.State.Should().Be(ConnectionState.Closed);
    }

    [Fact]
    public async Task CallingTheMethod_SendsNothing() {
        var listener = new TextListener();
        await using var session = NewSession();
        using (SqlCommandListeners.Add(listener)) {
            var query = KeyOrderSearches.Flat("someone", null);
            listener.Text.Should().BeEmpty();

            await session.RunAsync(query, Ct);
            listener.Text.Should().NotBeEmpty();
        }
    }

    private sealed class TextListener : ISqlCommandListener {
        public string Text { get; private set; } = "";

        public void OnCommand(DbCommand command) {
            if (command.CommandText.Contains("key_orders", StringComparison.Ordinal)) Text = command.CommandText;
        }
    }

    public void Dispose() {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(_path + suffix))
                File.Delete(_path + suffix);
    }
}
