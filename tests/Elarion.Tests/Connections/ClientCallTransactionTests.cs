using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Pipeline;
using Elarion.Tests.Connections.Calls;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Connections;

/// <summary>A host whose modules declare client calls.</summary>
public sealed class ClientCallsFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddElarionConnections();
        // The fixture migrates, which needs a store.
        services.AddElarionPostgreSqlDevices();
        ClientCallTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
    }
}

/// <summary>A client call refuses to run in the transaction of the caller, with EF Core and without (spec 0133, FR-006).</summary>
[Trait("Category", "Integration")]
public sealed class ClientCallTransactionTests(ClientCallsFixture fixture) : IClassFixture<ClientCallsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task ItThrows_UntilTheTransactionHasEnded(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var calls = scope.Get<IClientCalls>();
        // A statement on its own holds no transaction.
        await scope.WriteBusinessRowAsync("before", Ct);
        (await AskAsync()).Should().Be(ClientCallErrorCodes.NotConnected);

        await using (var open = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            await scope.WriteBusinessRowAsync("inside", Ct);
            await FluentActions.Awaiting(AskAsync).Should().ThrowAsync<InvalidOperationException>().WithMessage("*NoTransaction*");
            await open.CommitAsync(Ct);
        }

        (await AskAsync()).Should().Be(ClientCallErrorCodes.NotConnected);
        return;

        async Task<string?> AskAsync() {
            return ClientCallTests.Code(await calls.CallAsync(ClientCallTarget.Principal("nobody"), new BlinkLamp(),
                cancellationToken: Ct));
        }
    }
}
