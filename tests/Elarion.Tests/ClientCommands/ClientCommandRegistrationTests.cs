using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Hosting;
using Elarion.ClientCommands;
using Elarion.Hosting;
using Elarion.Tests.Connections.Commands;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Elarion.Tests.ClientCommands;

/// <summary>Who has client commands, and who is refused (spec 0144, FR-002, FR-020, FR-021).</summary>
public sealed class ClientCommandRegistrationTests {
    [Fact]
    public void FR020_AHostOnPostgreSql_HasThemByReferencingThePackage() {
        var builder = Compose(ElarionDatabaseKind.PostgreSql);

        using var host = builder.Build();

        host.Services.GetServices<IHostedService>().OfType<ClientCommandWatches>().Should().ContainSingle();
        builder.Services.Should().ContainSingle(static service => service.ServiceType == typeof(IClientCommands));
    }

    [Theory]
    [InlineData(ElarionDatabaseKind.Sqlite)]
    [InlineData(ElarionDatabaseKind.InMemory)]
    public void FR021_AHostOnAnotherDatabase_IsRefused(ElarionDatabaseKind kind) {
        var build = () => Compose(kind).Build();

        build.Should().Throw<InvalidOperationException>().WithMessage(
            "*ShowMessage of module ClientCommandTests (and 1 more) is a client command, and no IClientCommands is registered: "
            + "reference Elarion.ClientCommands*UsePostgreSql*AddElarionInMemoryClientCommands()*");
    }

    [Fact]
    public async Task FR021_FR023_ATestHostWithoutADatabase_TakesTheOnesInMemory() {
        var builder = Compose(ElarionDatabaseKind.InMemory);
        builder.Services.AddElarionInMemoryClientCommands();

        using var host = builder.Build();
        await using var caller = new CommandCaller(host.Services);
        var command = await caller.SendAsync(new UpdateKiosk("4.2"));

        (await caller.TakeAsync())!.Id.Should().Be(command);
    }

    [Fact]
    public async Task FR023_OnesInMemory_ReplaceThoseOnPostgreSql() {
        var builder = Compose(ElarionDatabaseKind.PostgreSql);
        builder.Services.AddElarionInMemoryClientCommands();

        using var host = builder.Build();
        await using var caller = new CommandCaller(host.Services);

        (await caller.Commands.FindAsync(await caller.SendAsync(new UpdateKiosk("4.2")), TestContext.Current.CancellationToken))
            .Should().NotBeNull("it needs no database");
    }

    [Fact]
    public void FR002_ANameThatTwoAssembliesDeclare_IsRefusedAtTheStart() {
        using var services = new ServiceCollection().AddLogging().AddElarionInMemoryClientCommands()
            .AddSingleton(Declared(typeof(string))).AddSingleton(Declared(typeof(int))).BuildServiceProvider();

        var start = () => services.GetServices<IHostedService>().ToList();

        start.Should().Throw<InvalidOperationException>().WithMessage("*'kiosk.update' is declared twice*");

        static ClientCommandDescriptor Declared(Type type) {
            return new ClientCommandDescriptor {
                Name = "kiosk.update", Type = type, Expires = TimeSpan.FromMinutes(1), RunsFor = TimeSpan.FromMinutes(1)
            };
        }
    }

    [Fact]
    public void ARepeatedCall_ChangesTheSameOptions_AndRegistersNothingTwice() {
        var services = new ServiceCollection().AddLogging()
            .AddElarionPostgreSqlClientCommands(static options => options.Retention = TimeSpan.FromDays(7));
        var count = services.Count;

        services.AddElarionPostgreSqlClientCommands();

        services.Count.Should().Be(count);
        services.Single(static service => service.ServiceType == typeof(ClientCommandsOptions)).ImplementationInstance
            .Should().BeOfType<ClientCommandsOptions>().Which.Retention.Should().Be(TimeSpan.FromDays(7));
        var none = () => services.AddElarionPostgreSqlClientCommands(static options => options.Retention = TimeSpan.Zero);
        none.Should().Throw<ArgumentException>();
    }

    private static HostApplicationBuilder Compose(ElarionDatabaseKind kind) {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Services.AddLogging();
        ElarionComposition.Compose(builder, elarion => elarion.UseDatabase(new ElarionDatabase {
            Kind = kind, ConnectionString = kind == ElarionDatabaseKind.InMemory ? null : "Host=unused"
        }), static elarion => {
            ClientCommandTestsModuleElarionModuleServices.RecordUses(elarion.Services, false);
            ClientCommandTestsModuleElarionModuleServices.ConfigureDefaultServices(elarion.Services);
            ClientCommandsPackageDefaults.Register(elarion);
        }, static (services, validate) => services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate }));
        return builder;
    }
}
