using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>Spec 0116: the question whether the database answers, on the ways a host names its database.</summary>
public sealed class SqlDatabaseProbeTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheProbe_AsksSqlite() {
        var folder = Directory.CreateTempSubdirectory("elarion-probe-").FullName;
        try {
            await using (var there = new ServiceCollection().AddElarionSqlite($"Data Source={folder}/app.db;Pooling=False").BuildServiceProvider())
                (await Probe(there).ProbeAsync(TimeSpan.FromSeconds(5), Ct)).Should().Be(DatabaseProbeResult.Answered);

            await using var missing = new ServiceCollection().AddElarionSqlite($"Data Source={folder}/none/app.db").BuildServiceProvider();
            var result = await Probe(missing).ProbeAsync(TimeSpan.FromSeconds(5), Ct);
            result.HasAnswered.Should().BeFalse();
            result.Reason.Should().NotBeEmpty();
        }
        finally {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task ADatabaseThatCannotBeReached_MayComeLater_AndTheReasonHoldsNoPassword() {
        await using var services = new ServiceCollection().AddLogging()
            .AddElarionPostgreSql("Host=127.0.0.1;Port=1;Database=app;Username=u;Password=hunter2").BuildServiceProvider();

        var result = await Probe(services).ProbeAsync(TimeSpan.FromSeconds(5), Ct);

        result.HasAnswered.Should().BeFalse();
        result.MayPass.Should().BeTrue();
        result.Reason.Should().Contain("127.0.0.1:1").And.NotContain("hunter2");
        result.Exception.Should().BeAssignableTo<DbException>();
    }

    [Fact]
    public async Task ADatabaseThatHangs_IsGivenUpInTime() {
        // A driver that ignores its token, as Npgsql does while it waits for a server that accepted and says nothing.
        await using var services = new ServiceCollection().AddElarionSqlDatabase(static _ => new HangingDataSource())
            .BuildServiceProvider();
        var took = Stopwatch.StartNew();

        var result = await Probe(services).ProbeAsync(TimeSpan.FromMilliseconds(200), Ct);

        took.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
        result.Should().Be(new DatabaseProbeResult { HasAnswered = false, MayPass = true, Reason = "No answer within 0.2 seconds" });
    }

    [Fact]
    public async Task ACallerThatCancels_GetsNoAnswer() {
        await using var services = new ServiceCollection().AddElarionSqlDatabase(static _ => new HangingDataSource())
            .BuildServiceProvider();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var act = () => Probe(services).ProbeAsync(TimeSpan.FromSeconds(30), cancel.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static IDatabaseProbe Probe(IServiceProvider services) {
        return services.GetRequiredService<IDatabaseProbe>();
    }

    private sealed class HangingDataSource : DbDataSource {
        public override string ConnectionString => "";

        protected override DbConnection CreateDbConnection() {
            return new HangingConnection();
        }
    }

    private sealed class HangingConnection : DbConnection {
        [AllowNull]
        public override string ConnectionString { get; set; } = "";

        public override string Database => "";

        public override string DataSource => "";

        public override string ServerVersion => "";

        public override ConnectionState State => ConnectionState.Closed;

        public override Task OpenAsync(CancellationToken cancellationToken) {
            return Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None);
        }

        public override void Open() {
            throw new NotSupportedException();
        }

        public override void Close() {
        }

        public override void ChangeDatabase(string databaseName) {
            throw new NotSupportedException();
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) {
            throw new NotSupportedException();
        }

        protected override DbCommand CreateDbCommand() {
            throw new NotSupportedException();
        }
    }
}
