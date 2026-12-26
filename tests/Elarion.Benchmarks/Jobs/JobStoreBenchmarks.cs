using System.Text.Json;
using System.Text.Json.Serialization;
using BenchmarkDotNet.Attributes;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.Migrations;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.Jobs;

// What an enqueue costs on the request path, on real PostgreSQL (spec 0068; Testcontainers, requires a Docker-compatible
// runtime): a command's unit of work that publishes an event with one consumer, with and without a job enqueued beside it.
// The claims are the queue's: see Queues/QueueStoreBenchmarks.cs.
//
//   dotnet run --project tests/Elarion.Benchmarks -c Release -- --filter "*JobStore*" --job short
[MemoryDiagnoser]
public class JobStoreBenchmarks {
    private PostgreSqlContainer _container = null!;
    private ServiceProvider _services = null!;
    private int _counter;

    [GlobalSetup]
    public void Setup() {
        _container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        _container.StartAsync().GetAwaiter().GetResult();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(_container.GetConnectionString());
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        services.ConfigureElarionJson(options => options.TypeInfoResolvers.Add(JobBenchmarkJsonContext.Default));
        services.AddSingleton(new EventSubscriptionDescriptor {
            ConsumerId = "bench-consumer",
            Name = "bench.consumer",
            EventType = typeof(JobBenchmarkEvent),
            Plane = EventPlane.Integration,
            ServiceType = typeof(JobStoreBenchmarks),
            InvokeAsync = static (_, _, _, _) => ValueTask.CompletedTask
        });
        services.AddElarionQueues(configure: static options => options.RunWorker = false);
        services.AddElarionJobs();
        services.AddElarionJournals(configure: static options => options.RunWorker = false);
        services.AddElarionDurableEvents();
        services.AddSingleton(new JobDescriptor {
            Name = "bench.job",
            Module = "Bench",
            HandlerType = typeof(JobStoreBenchmarks),
            CommandType = typeof(JobBenchmarkCommand),
            RunsInTransaction = true,
            Serialize = static (command, options) => JsonSerializer.Serialize((JobBenchmarkCommand)command,
                JobBenchmarkJsonContext.Default.JobBenchmarkCommand),
            Deserialize = static (json, _) => JsonSerializer.Deserialize(json, JobBenchmarkJsonContext.Default.JobBenchmarkCommand)!,
            DispatchAsync = static (_, _, _) => ValueTask.FromResult<AppError?>(null)
        });
        _services = services.BuildServiceProvider();
        _services.GetRequiredService<IMigrationRunner>().MigrateAsync().GetAwaiter().GetResult();
    }

    [GlobalCleanup]
    public void Cleanup() {
        _services.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _container.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [Benchmark(Baseline = true)]
    public async Task PublishInACommand() {
        await using var scope = _services.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await using var unit = await unitOfWork.BeginAsync(new UnitOfWorkOptions(), CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>()
            .PublishAsync(new JobBenchmarkEvent(++_counter));
        await unit.CommitAsync(CancellationToken.None);
    }

    [Benchmark]
    public async Task PublishAndEnqueueInACommand() {
        await using var scope = _services.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await using var unit = await unitOfWork.BeginAsync(new UnitOfWorkOptions(), CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<IIntegrationEventBus>()
            .PublishAsync(new JobBenchmarkEvent(++_counter));
        await scope.ServiceProvider.GetRequiredService<IJobs>()
            .EnqueueAsync(new JobBenchmarkCommand(_counter), new JobOptions { Delay = TimeSpan.FromDays(1) }, CancellationToken.None);
        await unit.CommitAsync(CancellationToken.None);
    }
}

public sealed record JobBenchmarkCommand(int Value) : ICommand;

public sealed record JobBenchmarkEvent(int Id) : IIntegrationEvent;

[JsonSerializable(typeof(JobBenchmarkCommand))]
[JsonSerializable(typeof(JobBenchmarkEvent))]
internal sealed partial class JobBenchmarkJsonContext : JsonSerializerContext;
