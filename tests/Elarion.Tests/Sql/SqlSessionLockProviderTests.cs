using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Sql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// A lock on a session whose database is neither PostgreSQL nor SQLite is refused before any statement is sent
/// (spec 0024), so a lock never silently protects nothing on a provider without locks.
/// </summary>
public sealed class SqlSessionLockProviderTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Locks_OnAProviderOtherThanPostgreSqlOrSqlite_AreRefused() {
        var connection = new OtherConnection();
        var session = connection.AsSqlSession(new OtherTransaction(connection));

        var row = async () => await session.FindAsync(KeyOrder.ByKey(Guid.CreateVersion7()), RowLockMode.NoKeyUpdate, Ct);
        var advisory = async () => await session.AdvisoryLockAsync("billing-account", "1", Ct);
        var tryAdvisory = async () => await session.TryAdvisoryLockAsync("billing-account", "1", Ct);

        await row.Should().ThrowAsync<NotSupportedException>().WithMessage("*need PostgreSQL or SQLite*");
        await advisory.Should().ThrowAsync<NotSupportedException>().WithMessage("*need PostgreSQL or SQLite*");
        await tryAdvisory.Should().ThrowAsync<NotSupportedException>().WithMessage("*need PostgreSQL or SQLite*");
        connection.CommandsCreated.Should().Be(0, "nothing is sent to a database that cannot lock");
    }

    [Fact]
    public async Task FindLocked_AModeThatDoesNotExist_IsRejected() {
        var connection = new OtherConnection();
        var session = connection.AsSqlSession(new OtherTransaction(connection));

        var row = async () => await session.FindAsync(KeyOrder.ByKey(Guid.CreateVersion7()), (RowLockMode)42, Ct);

        await row.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    private sealed class OtherConnection : DbConnection {
        public int CommandsCreated { get; private set; }

        [AllowNull]
        public override string ConnectionString { get; set; } = "";

        public override string Database => "other";

        public override string DataSource => "other";

        public override string ServerVersion => "1";

        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) {
        }

        public override void Close() {
        }

        public override void Open() {
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) {
            return new OtherTransaction(this);
        }

        protected override DbCommand CreateDbCommand() {
            CommandsCreated++;
            throw new InvalidOperationException("No statement may reach this connection.");
        }
    }

    private sealed class OtherTransaction(DbConnection connection) : DbTransaction {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection => connection;

        public override void Commit() {
        }

        public override void Rollback() {
        }
    }
}
