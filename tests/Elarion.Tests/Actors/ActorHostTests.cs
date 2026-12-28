using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Actors;
using Elarion.Hosting;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.Actors;

/// <summary>Spec 0157, FR-008: actors in a host composed as an application's is, which has no PostgreSQL.</summary>
public sealed class ActorHostTests : IDisposable {
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("elarion-actor-host-");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        _directory.Delete(true);
    }

    [Fact]
    public async Task Spec0157_FR008_WithoutADatabase_TheHostStarts_AndItsActorsWork() {
        using var host = Build(static elarion => elarion.UseInMemory());
        await host.StartAsync(Ct);
        var gauge = host.Services.GetRequiredService<IActorSystem>().Get<IGauge>("press");

        (await gauge.Last()).Should().BeNull();
        await gauge.Report(7);

        (await gauge.Last()).Should().Be(7);
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task Spec0157_FR008_OnSqlite_AnActorBeginsWithWhatTheApplicationStored() {
        using var host = Build(elarion => elarion.UseSqlite($"Data Source={Path.Combine(_directory.FullName, "app.db")}"));
        await host.StartAsync(Ct);
        await using (var scope = host.Services.CreateAsyncScope()) {
            var db = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            await db.ExecuteAsync($"CREATE TABLE readings (machine TEXT PRIMARY KEY, value INTEGER NOT NULL)", Ct);
            await db.ExecuteAsync($"INSERT INTO readings (machine, value) VALUES ({"press"}, {42})", Ct);
        }

        var actors = host.Services.GetRequiredService<IActorSystem>();

        (await actors.Get<IGauge>("press").Last()).Should().Be(42, "it read the row before its first call");
        (await actors.Get<IGauge>("lathe").Last()).Should().BeNull();
        await host.StopAsync(Ct);
    }

    private static IHost Build(Action<IElarionBuilder> database) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Services.AddLogging();
        builder.Services.AddElarionMigrations(static options => options.ApplyOnStartup = false);
        ElarionComposition.Compose(builder, database, static elarion => {
            elarion.Services.AddElarionActorSystem();
            elarion.Services.AddElarionActor(new ActorRegistration<GaugeActor, string, IGauge> {
                Name = "Gauge",
                Options = new ActorOptions(),
                Activator = static (services, context) => new GaugeActor(context, services.GetRequiredService<IServiceScopeFactory>()),
                Facade = static handle => new GaugeFacade(handle)
            });
        }, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
        return builder.Build();
    }

    private interface IGauge : IActorFacade<string> {
        ValueTask Report(int value);
        ValueTask<int?> Last();
    }

    private sealed class GaugeActor(IActorContext<string> context, IServiceScopeFactory scopes) : IActorLifecycle {
        private int? _last;

        public async ValueTask OnActivateAsync(CancellationToken cancellationToken) {
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<ISqlSession>() is not { } db) return;

            await using var command = ((SqliteConnection)await db.GetConnectionAsync(cancellationToken)).CreateCommand();
            command.CommandText = "SELECT value FROM readings WHERE machine = $machine";
            command.Parameters.AddWithValue("$machine", context.Key);
            if (await command.ExecuteScalarAsync(cancellationToken) is long stored) _last = (int)stored;
        }

        public Task Report(int value) {
            _last = value;
            return Task.CompletedTask;
        }

        public Task<int?> Last() {
            return Task.FromResult(_last);
        }
    }

    // What the generator writes for an actor of an application.
    private sealed class GaugeFacade(ActorHandle<GaugeActor> handle) : IGauge {
        public async ValueTask Report(int value) {
            await handle.InvokeAsync(new Item(async actor => {
                await actor.Report(value);
                return null;
            }));
        }

        public ValueTask<int?> Last() {
            return handle.InvokeAsync(new Item(static actor => actor.Last()));
        }

        private sealed class Item(Func<GaugeActor, Task<int?>> call) : ActorWorkItem<GaugeActor, int?> {
            public override string MethodName => "Gauge";

            protected override async ValueTask<int?> InvokeAsync(GaugeActor actor, CancellationToken cancellationToken) {
                return await call(actor);
            }
        }
    }
}
