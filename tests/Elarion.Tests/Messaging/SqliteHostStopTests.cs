using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Messaging;
using Elarion.Migrations;
using Elarion.Tests.Events;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Messaging;

/// <summary>
/// A host on SQLite stops while a handler holds the file in its transaction (spec 0068, FR-039). The host asks its workers to stop one after
/// the other, and each of them writes to that file.
/// </summary>
public sealed class SqliteHostStopTests : IDisposable {
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("elarion_host_stop_");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(nameof(ProjectOrder))] // A handler of a queue.
    [InlineData(nameof(ParcelHistory))] // A handler of a journal.
    public async Task Spec0068_FR039_AStoppingHost_CancelsAHandlerThatHoldsTheFile_AfterItsGrace(string holder) {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddLogging();
        builder.Services.AddElarionSqlite(new SqliteConnectionStringBuilder {
            DataSource = Path.Combine(_directory.FullName, "app.db"), Pooling = false
        }.ConnectionString);
        builder.Services.AddElarionMigrations(static options => options.ApplyOnStartup = false);
        EventSetup.Add(builder.Services);
        using var host = builder.Build();
        await host.Services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        var holds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Services.GetRequiredService<EventScript>().Behavior = async call => {
            if (call.Consumer != holder) return Result.Success();

            holds.TrySetResult();
            await Task.Delay(Timeout.Infinite, call.Token);
            return Result.Success();
        };
        // Several, so more work is due while one handler has the file, and the workers wait for it as well.
        await PublishAsync(host);
        await host.StartAsync(Ct);
        await holds.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await Task.Delay(500, Ct);

        var watch = Stopwatch.StartNew();
        await host.StopAsync(CancellationToken.None);

        // The grace is 0.2 seconds; the driver waits for the file for 30.
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(15));
    }

    private static async Task PublishAsync(IHost host) {
        await using var scope = host.Services.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>();
        for (var number = 1; number <= 3; number++) {
            await bus.PublishAsync(new OrderPlaced("held", number), Ct);
            await bus.PublishAsync(new ParcelPacked("held", number), Ct);
        }
    }

    public void Dispose() {
        _directory.Delete(true);
    }
}
