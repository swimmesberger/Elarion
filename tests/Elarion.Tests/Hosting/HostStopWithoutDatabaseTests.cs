using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Elarion.Connections.PostgreSql;
using Elarion.Journals;
using Elarion.Queues;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Hosting;

/// <summary>
/// A host stops while its database is away. A connection may fail at that moment for another reason than the stop, and that is no
/// failure of the worker that asked for it: the host would throw it from its stop.
/// </summary>
public sealed class HostStopWithoutDatabaseTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // Such a node only stores which consumers it knows.
    public async Task AWorkerWhoseConnectionFailsDuringTheStop_EndsQuietly(bool runsJournals) {
        var database = new LostDatabase();
        using var host = Build(database, services => {
            EventSetup.Add(services);
            services.Configure<JournalsOptions>(options => options.RunWorker = runsJournals);
        });
        await host.StartAsync(Ct);
        await database.AskedAsync(2);

        await host.StopAsync(CancellationToken.None);

        AssertQuiet(host, typeof(QueueWorker), typeof(JournalWorker));
    }

    [Fact]
    public async Task TheCleanUpOfClientCalls_WhoseConnectionFailsDuringTheStop_EndsQuietly() {
        var database = new LostDatabase();
        var time = new FakeTimeProvider();
        using var host = Build(database, services => {
            services.AddSingleton<TimeProvider>(time);
            services.AddElarionPostgreSqlClientCalls();
            services.ReplaceNodeHints(new LostHints());
        });
        await host.StartAsync(Ct);
        // The service makes its timer some time after the start.
        await database.AskedAsync(1, () => time.Advance(PostgreSqlClientCallRelay.CleanUpInterval));

        await host.StopAsync(CancellationToken.None);

        AssertQuiet(host, typeof(PostgreSqlClientCallRelay));
    }

    private static IHost Build(LostDatabase database, Action<IServiceCollection> configure) {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Services.AddSingleton<ILoggerProvider, JobLogs>();
        builder.Services.AddElarionSqlDatabase(_ => database);
        configure(builder.Services);
        return builder.Build();
    }

    private static void AssertQuiet(IHost host, params Type[] workers) {
        var services = host.Services.GetServices<IHostedService>().OfType<BackgroundService>().ToArray();
        foreach (var worker in workers) Assert.True(services.Single(worker.IsInstanceOfType).ExecuteTask!.IsCompletedSuccessfully, worker.Name);

        var logs = host.Services.GetServices<ILoggerProvider>().OfType<JobLogs>().Single();
        Assert.DoesNotContain(logs.Entries, static entry => entry.Level > LogLevel.Information);
        Assert.Equal(workers.Length, logs.Entries.Count(static entry => entry.Level == LogLevel.Debug
                                                                       && entry.Message.Contains(nameof(LostDatabaseException), StringComparison.Ordinal)));
    }

    private sealed class LostDatabaseException() : DbException("Failed to connect.");

    /// <summary>A database that does not answer, and whose connections fail once the caller is told to stop.</summary>
    private sealed class LostDatabase : DbDataSource {
        private int _asked;

        public override string ConnectionString => "";

        protected override DbConnection CreateDbConnection() {
            return new LostConnection(this);
        }

        /// <summary>Waits until so many connections were asked for.</summary>
        public async Task AskedAsync(int connections, Action? meanwhile = null) {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            while (Volatile.Read(ref _asked) < connections) {
                meanwhile?.Invoke();
                await Task.Delay(10, timeout.Token);
            }
        }

        public async Task FailAsync(CancellationToken cancellationToken) {
            var stop = Task.Delay(Timeout.Infinite, cancellationToken);
            Interlocked.Increment(ref _asked);
            await stop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw new LostDatabaseException();
        }
    }

    private sealed class LostConnection(LostDatabase database) : DbConnection {
        [AllowNull]
        public override string ConnectionString { get; set; } = "";

        public override string Database => "";

        public override string DataSource => "";

        public override string ServerVersion => "";

        public override ConnectionState State => ConnectionState.Closed;

        public override Task OpenAsync(CancellationToken cancellationToken) {
            return database.FailAsync(cancellationToken);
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
