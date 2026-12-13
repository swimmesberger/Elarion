using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.EntityFrameworkCore.HostProvider;

/// <summary>
/// Spec 0052 in the composition entry: <c>UseDbContextProvider</c> names the host's EF Core provider once and after the
/// database, a host that composes a context needing it without one refuses to start, and <c>UseDbContext&lt;T&gt;()</c>
/// gives the application's own context the host's provider. The tests call the package default the generated
/// composition calls, as <c>CompositionEntryTests</c> does.
/// </summary>
public sealed class HostDbContextProviderCompositionTests : IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_host_provider_entry_" + Guid.CreateVersion7().ToString("N") + ".db");

    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AHostThatComposesAModulesContext_WithoutAProvider_RefusesToStart_NamingTheContext() {
        var builder = Builder();
        Compose(builder, elarion => elarion.UseSqlite(ConnectionString),
            static elarion => elarion.Services.AddElarionDbContext<ModuleDbContext>());

        using var host = builder.Build();
        var act = () => host.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*ModuleDbContext takes its EF Core provider from the host, and the host names none: call UseDbContextProvider*");
    }

    [Fact]
    public async Task AHostThatNamesTheProvider_Starts() {
        var builder = Builder();
        Compose(builder, elarion => elarion
                .UseSqlite(ConnectionString)
                .UseDbContextProvider(static (options, connection) => options.UseSqlite(connection)),
            static elarion => elarion.Services.AddElarionDbContext<ModuleDbContext>());

        using var host = builder.Build();
        await host.StartAsync(Ct);
        await host.StopAsync(Ct);
    }

    [Fact]
    public void UseDbContextProvider_BeforeTheDatabase_Throws() {
        var builder = Builder();

        var act = () => Compose(builder,
            static elarion => elarion.UseDbContextProvider(static (options, connection) => options.UseSqlite(connection)),
            static _ => { });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("UseDbContextProvider names the EF Core provider of the host's database: call UsePostgreSql or UseSqlite before it.");
    }

    [Fact]
    public void UseDbContextProvider_Twice_Throws() {
        var builder = Builder();

        var act = () => Compose(builder, elarion => elarion
                .UseSqlite(ConnectionString)
                .UseDbContextProvider(static (options, connection) => options.UseSqlite(connection))
                .UseDbContextProvider(static (options, connection) => options.UseSqlite(connection)),
            static _ => { });

        act.Should().Throw<InvalidOperationException>().WithMessage("The host names its EF Core provider twice*");
    }

    // The application's own context: UseDbContext<T>() takes the host's provider and commits with the session.
    [Fact]
    public async Task UseDbContext_WithoutAProviderDelegate_TakesTheHostsProvider() {
        await using (var connection = new SqliteConnection(ConnectionString)) {
            await connection.OpenAsync(Ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE notes (id TEXT PRIMARY KEY, text TEXT NOT NULL);";
            await command.ExecuteNonQueryAsync(Ct);
        }

        var builder = Builder();
        Compose(builder, elarion => elarion
            .UseSqlite(ConnectionString)
            .UseDbContextProvider(static (options, connection) => options.UseSqlite(connection))
            .UseDbContext<PlainDbContext>(), static _ => { });
        using var host = builder.Build();
        var id = Guid.CreateVersion7().ToString("N");

        await using (var scope = host.Services.CreateAsyncScope()) {
            var context = scope.ServiceProvider.GetRequiredService<PlainDbContext>();
            context.Notes.Add(new Note { Id = id, Text = "application" });
            await context.SaveChangesAsync(Ct);
        }

        await using (var scope = host.Services.CreateAsyncScope()) {
            var context = scope.ServiceProvider.GetRequiredService<PlainDbContext>();
            (await context.Notes.CountAsync(note => note.Id == id, Ct)).Should().Be(1);
        }
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-journal", _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    private static HostApplicationBuilder Builder() {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings {
            EnvironmentName = Environments.Production
        });
        builder.Services.AddLogging();
        return builder;
    }

    // The generated composition: the module's registration, then the package's default.
    private static IElarionBuilder Compose(
        IHostApplicationBuilder builder,
        Action<IElarionBuilder>? configure,
        Action<IElarionBuilder> compose) {
        return ElarionComposition.Compose(builder, configure, elarion => {
            compose(elarion);
            EntityFrameworkUnitOfWorkPackageDefaults.Register(elarion);
        }, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
    }
}
