using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Elarion.Actors;
using Elarion.Connections;
using Elarion.Connections.Simulation;
using Elarion.Migrations;
using Elarion.Pipeline;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The framework paths that run a module's code enter its module code (ADR-0172), so the SQL session takes on the
/// module's role: a stream handler's startup and every step of its sequence, an actor's turns, a connection observer, a
/// code migration step and its scope, a seed. Each only while the host tracks module code.
/// </summary>
public sealed class ModuleCodeEntryTests(SqliteMigrationsFixture fixture) : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AStreamHandler_StartsAndReadsEveryStepAsItsModuleCode_AndTheCallerReadsAsItsOwn() {
        var decorator = new StreamModuleCodeDecorator<string, Type?>(new CapturingStreamHandler(),
            new StreamHandlerMetadata(typeof(CapturingStreamHandler), typeof(string), typeof(Type),
                static () => []));
        var seen = new List<Type?>();

        using (ModuleCode.Enter(typeof(ModuleCodeEntryTests))) {
            var started = await decorator.HandleAsync("read", Ct);
            ModuleCode.Current.Should().Be(typeof(ModuleCodeEntryTests));

            await foreach (var item in started.Value!.WithCancellation(Ct)) {
                seen.Add(item);
                // The consumer of the stream is the caller's code between steps.
                ModuleCode.Current.Should().Be(typeof(ModuleCodeEntryTests));
            }
        }

        // The startup, then two steps of the sequence.
        seen.Should().Equal(typeof(CapturingStreamHandler), typeof(CapturingStreamHandler),
            typeof(CapturingStreamHandler));
        ModuleCode.Current.Should().BeNull();
    }

    [Fact]
    public async Task ARefusedStream_PassesThroughUnwrapped() {
        var decorator = new StreamModuleCodeDecorator<string, Type?>(new RefusingStreamHandler(),
            new StreamHandlerMetadata(typeof(RefusingStreamHandler), typeof(string), typeof(Type), static () => []));

        var started = await decorator.HandleAsync("read", Ct);

        started.IsSuccess.Should().BeFalse();
    }

    [Fact]
    public async Task AnActorsTurns_RunAsTheActorsModuleCode_NotAsTheFirstCallers() {
        await using var provider = ActorProvider(tracked: true);
        var probe = provider.GetRequiredService<IActorSystem>().Get<IModuleCodeProbe>("a");

        using (ModuleCode.Enter(typeof(ModuleCodeEntryTests))) {
            (await probe.Current(Ct)).Should().Be(typeof(ModuleCodeProbeActor));
            ModuleCode.Current.Should().Be(typeof(ModuleCodeEntryTests));
        }

        (await probe.Current(Ct)).Should().Be(typeof(ModuleCodeProbeActor));
    }

    [Fact]
    public async Task WithoutTracking_AnActorEntersNoModuleCode() {
        await using var provider = ActorProvider(tracked: false);

        (await provider.GetRequiredService<IActorSystem>().Get<IModuleCodeProbe>("a").Current(Ct)).Should().BeNull();
    }

    [Fact]
    public async Task AConnectionObserver_RunsAsItsOwnModuleCode_NotAsTheConnectionsHandler() {
        var observer = new ModuleCodeObserver();
        var services = new ServiceCollection();
        services.AddSingleton(ModuleCodeTracking.Instance);
        services.AddElarionConnections();
        services.AddSingleton<IClientConnectionObserver>(observer);
        await using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IClientConnectionRegistry>();

        using (ModuleCode.Enter(typeof(ModuleCodeEntryTests))) {
            await registry.RegisterAsync(new SimulatedClientConnection("user-1", connectionId: "conn-1"), Ct);
            await registry.UnregisterAsync("conn-1", Ct);
            ModuleCode.Current.Should().Be(typeof(ModuleCodeEntryTests));
        }

        observer.Seen.Should().Equal(typeof(ModuleCodeObserver), typeof(ModuleCodeObserver));
    }

    [Fact]
    public async Task ACodeMigrationStep_AndASeed_RunAsTheirModuleCode_WhenTheHostTracksIt() {
        var step = new ProbeStep();
        var seed = new ProbeSeed();
        await using var provider = MigrationProvider(step, seed, tracked: true);

        await provider.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        await provider.SeedAsync(Ct);

        step.Seen.Should().Be(typeof(ProbeStep));
        seed.Seen.Should().Be(typeof(ProbeSeed));
        ModuleCode.Current.Should().BeNull();
    }

    [Fact]
    public async Task WithoutTracking_ACodeMigrationStepEntersNoModuleCode() {
        var step = new ProbeStep();
        var seed = new ProbeSeed();
        await using var provider = MigrationProvider(step, seed, tracked: false);

        await provider.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        await provider.SeedAsync(Ct);

        step.Seen.Should().BeNull();
        seed.Seen.Should().BeNull();
    }

    private ServiceProvider MigrationProvider(ProbeStep step, ProbeSeed seed, bool tracked) {
        var services = new ServiceCollection();
        services.AddLogging();
        if (tracked) services.AddSingleton(ModuleCodeTracking.Instance);
        services.AddElarionSqlite(fixture.CreateConnectionString());
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            options.AddCodeMigrations(step);
        });
        services.AddSingleton<ISeedData>(seed);
        return services.BuildServiceProvider();
    }

    private static ServiceProvider ActorProvider(bool tracked) {
        var services = new ServiceCollection();
        if (tracked) services.AddSingleton(ModuleCodeTracking.Instance);
        services.AddElarionActorSystem();
        services.AddElarionActor(new ActorRegistration<ModuleCodeProbeActor, string, IModuleCodeProbe> {
            Name = "ModuleCodeProbe",
            Options = new ActorOptions(),
            Activator = static (_, _) => new ModuleCodeProbeActor(),
            Facade = static handle => new ModuleCodeProbeFacade(handle)
        });
        return services.BuildServiceProvider();
    }

    private sealed class CapturingStreamHandler : IStreamHandler<string, Type?> {
        public ValueTask<Result<IAsyncEnumerable<Type?>>> HandleAsync(string request, CancellationToken ct) {
            var startup = ModuleCode.Current;
            return ValueTask.FromResult(Result<IAsyncEnumerable<Type?>>.Success(Read(startup)));
        }

        private static async IAsyncEnumerable<Type?> Read(Type? startup) {
            yield return startup;
            await Task.Yield();
            yield return ModuleCode.Current;
            await Task.Yield();
            yield return ModuleCode.Current;
        }
    }

    private sealed class RefusingStreamHandler : IStreamHandler<string, Type?> {
        public ValueTask<Result<IAsyncEnumerable<Type?>>> HandleAsync(string request, CancellationToken ct) {
            return ValueTask.FromResult(Result<IAsyncEnumerable<Type?>>.Failure(AppError.NotFound("No stream.")));
        }
    }

    public interface IModuleCodeProbe : IActorFacade<string> {
        ValueTask<Type?> Current(CancellationToken cancellationToken = default);
    }

    public sealed class ModuleCodeProbeActor {
        public async Task<Type?> Current() {
            await Task.Yield();
            return ModuleCode.Current;
        }
    }

    private sealed class ModuleCodeProbeFacade(ActorHandle<ModuleCodeProbeActor> handle) : IModuleCodeProbe {
        public ValueTask<Type?> Current(CancellationToken cancellationToken = default) {
            return handle.InvokeAsync(new CurrentItem(), cancellationToken);
        }

        private sealed class CurrentItem : ActorWorkItem<ModuleCodeProbeActor, Type?> {
            public override string MethodName => "Current";

            protected override async ValueTask<Type?> InvokeAsync(ModuleCodeProbeActor actor,
                CancellationToken cancellationToken) {
                return await actor.Current().ConfigureAwait(false);
            }
        }
    }

    private sealed class ModuleCodeObserver : IClientConnectionObserver {
        public List<Type?> Seen { get; } = [];

        public ValueTask OnConnectedAsync(IClientConnectionSink connection, CancellationToken ct) {
            Seen.Add(ModuleCode.Current);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnDisconnectedAsync(ClientConnection connection, CancellationToken ct) {
            Seen.Add(ModuleCode.Current);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnIdentityPromotedAsync(ClientConnection previous, ClientConnection current,
            CancellationToken ct) {
            Seen.Add(ModuleCode.Current);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ProbeStep : ICodeMigration {
        public Type? Seen { get; private set; }

        public string Version => "1";

        public string Description => "probe";

        public Task ExecuteAsync(MigrationStepContext context, CancellationToken cancellationToken) {
            Seen = ModuleCode.Current;
            return Task.CompletedTask;
        }
    }

    private sealed class ProbeSeed : ISeedData {
        public Type? Seen { get; private set; }

        public string Description => "probe";

        public Task SeedAsync(IServiceProvider services, CancellationToken cancellationToken) {
            Seen = ModuleCode.Current;
            return Task.CompletedTask;
        }
    }
}
