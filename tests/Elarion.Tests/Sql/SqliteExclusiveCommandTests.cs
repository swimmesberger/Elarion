using AwesomeAssertions;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// Spec 0029 on SQLite (a database file per test): the shared scenarios, and what an exclusive command is there — the
/// command's write transaction already holds the database, so commands run one after another whatever their keys, and a
/// wait past the driver's busy timeout answers <c>concurrency.locked</c>.
/// </summary>
public sealed class SqliteExclusiveCommandTests : ExclusiveCommandTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_exclusive_" + Guid.CreateVersion7().ToString("N") + ".db");

    public SqliteExclusiveCommandTests() {
        SqliteKeyStatementsTests.CreateSchema(ConnectionString(30));
    }

    protected override bool IsAvailable => true;

    protected override string SkipReason => "";

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(new SqliteDataSource(ConnectionString(30))));
    }

    protected override void AddDatabase(IServiceCollection services, bool impatient) {
        // One second is the shortest wait Microsoft.Data.Sqlite allows before it reports a busy database.
        services.AddElarionSqlite(ConnectionString(impatient ? 1 : 30));
    }

    [Fact]
    public async Task DifferentKeys_OnSqlite_StillRunOneAfterAnother() {
        var names = new List<string>();
        for (var i = 0; i < Callers; i++) names.Add(await StoreCounterAsync());
        var probe = new Probe();
        await using var host = BuildHost(probe);

        var results = await ConcurrentSends.OfTheApplicationAsync<Count.Command, int>(
            host, caller => new Count.Command(names[caller]), Callers, Ct);

        results.Should().AllSatisfy(result => result.Value.Should().Be(1));
        probe.MostInside.Should().Be(1, "SQLite has one writer, and each command's transaction is a write transaction");
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            if (File.Exists(_path + suffix))
                File.Delete(_path + suffix);
    }

    private string ConnectionString(int timeoutSeconds) {
        return new SqliteConnectionStringBuilder {
            DataSource = _path, Pooling = false, DefaultTimeout = timeoutSeconds
        }.ConnectionString;
    }
}
