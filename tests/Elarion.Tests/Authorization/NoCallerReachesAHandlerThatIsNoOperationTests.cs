using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Grpc;
using Elarion.Tests.Operations;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// Spec 0086, scenario "A caller cannot reach a handler that is no operation" (FR-014 to FR-016): a caller who reaches
/// such a handler by its type, through gRPC, a connection, a custom transport or an endpoint of the host, is refused, the
/// handler does not run and a warning names it. The handlers are the generated pipelines of
/// <see cref="OperationEntryTestsModule"/>; the transports are the framework's.
/// </summary>
public sealed class NoCallerReachesAHandlerThatIsNoOperationTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A caller who holds every permission of the module: the refusal is not about a permission.
    private static readonly System.Security.Claims.ClaimsPrincipal Holder = OperationEntryHost.User("ed",
        ["entry.target", "entry.publish", "entry.tail", "entry.writePage", "entry.tailPages"], "Admin");

    [Fact]
    public async Task Spec0086_FR014_TheOperationInvoker_RefusesACallerAHandlerThatIsNoOperation() {
        await using var host = OperationEntryHost.Start();

        var refused = await OperationInvoker.InvokeAsync<WritePage.Command, string>(
            host.Services, new WritePage.Command("1"), OperationEntryHost.Caller(Holder), Ct);

        host.ShouldHaveRefused(nameof(WritePage), refused.Error);
    }

    [Fact]
    public async Task Spec0086_FR014_TheStreamInvoker_RefusesACallerAStreamHandlerThatIsNoOperation() {
        await using var host = OperationEntryHost.Start();

        var refused = await StreamOperationInvoker.InvokeAsync<TailPages.Request, string>(
            host.Services, new TailPages.Request(), OperationEntryHost.Caller(Holder), Ct);

        host.ShouldHaveRefused(nameof(TailPages), refused.Error);
    }

    [Fact]
    public async Task Spec0086_FR014_TheGrpcInvoker_RefusesACallerAHandlerThatIsNoOperation() {
        await using var host = OperationEntryHost.Start();
        var invoker = host.Services.GetRequiredService<GrpcOperationInvoker>();

        var call = async () => await invoker.InvokeUnaryAsync<WritePage.Command, string>(
            new WritePage.Command("1"), OperationEntryHost.GrpcCall(Holder, Ct));

        host.ShouldHaveRefused(nameof(WritePage), (await call.Should().ThrowAsync<RpcException>()).Which);
    }

    [Fact]
    public async Task Spec0086_FR014_TheGrpcStreamInvoker_RefusesACallerAStreamHandlerThatIsNoOperation() {
        await using var host = OperationEntryHost.Start();
        var invoker = host.Services.GetRequiredService<GrpcStreamOperationInvoker>();

        var call = async () => await invoker.InvokeServerStreamingAsync<TailPages.Request, string>(
            new TailPages.Request(), OperationEntryHost.GrpcCall(Holder, Ct));

        host.ShouldHaveRefused(nameof(TailPages), (await call.Should().ThrowAsync<RpcException>()).Which);
    }

    [Theory]
    [InlineData(ConnectionDispatchScopeMode.PerMessage)]
    [InlineData(ConnectionDispatchScopeMode.PerConnection)]
    public async Task Spec0086_FR014_TheConnectionInvoker_RefusesACallerAHandlerThatIsNoOperation(
        ConnectionDispatchScopeMode mode) {
        await using var host = OperationEntryHost.Start();
        await using var invoker = new ConnectionOperationInvoker(host.Services, OperationEntryHost.Connection(Holder),
            new ConnectionOperationInvokerOptions { ScopeMode = mode });

        var refused = await invoker.InvokeAsync<WritePage.Command, string>(new WritePage.Command("1"), Ct);

        host.ShouldHaveRefused(nameof(WritePage), refused.Error);
    }

    [Theory]
    [InlineData(ConnectionDispatchScopeMode.PerMessage)]
    [InlineData(ConnectionDispatchScopeMode.PerConnection)]
    public async Task Spec0086_FR014_TheConnectionInvoker_RefusesACallerAStreamHandlerThatIsNoOperation(
        ConnectionDispatchScopeMode mode) {
        await using var host = OperationEntryHost.Start();
        await using var invoker = new ConnectionOperationInvoker(host.Services, OperationEntryHost.Connection(Holder),
            new ConnectionOperationInvokerOptions { ScopeMode = mode });

        var refused = await invoker.InvokeStreamAsync<TailPages.Request, string>(new TailPages.Request(), Ct);

        host.ShouldHaveRefused(nameof(TailPages), refused.Error);
    }

    // A custom transport names the handler on a dispatcher of its own: the generated registration never maps a handler
    // that is no operation (FR-006), so this is the only way a dispatch by name reaches one.
    [Fact]
    public async Task Spec0086_FR014_ADispatchByName_OfACustomTransport_RefusesACallerAHandlerThatIsNoOperation() {
        await using var host = OperationEntryHost.Start();
        var dispatcher = new OperationDispatcher().Map<WritePage.Command, string>("custom.writePage").Freeze();
        await using var scope = host.Services.CreateDispatchScope(OperationEntryHost.Caller(Holder));

        var refused = await dispatcher.DispatchAsync("custom.writePage", new WritePage.Command("1"), scope.ServiceProvider,
            Ct);

        host.ShouldHaveRefused(nameof(WritePage), refused.Error);
    }

    [Theory]
    [InlineData(ConnectionDispatchScopeMode.PerMessage)]
    [InlineData(ConnectionDispatchScopeMode.PerConnection)]
    public async Task Spec0086_FR014_AConnectionsDispatchByName_RefusesACallerAHandlerThatIsNoOperation(
        ConnectionDispatchScopeMode mode) {
        await using var host = OperationEntryHost.Start();
        var dispatcher = new OperationDispatcher().Map<WritePage.Command, string>("custom.writePage").Freeze();
        await using var invoker = new ConnectionOperationInvoker(host.Services, OperationEntryHost.Connection(Holder),
            new ConnectionOperationInvokerOptions { ScopeMode = mode });

        var refused = await invoker.InvokeNamedAsync(dispatcher, "custom.writePage", new WritePage.Command("1"), Ct);

        host.ShouldHaveRefused(nameof(WritePage), refused.Error);
    }

    // An endpoint of the host resolves the handler by its type in the request's scope, as a hand-written route does.
    [Fact]
    public async Task Spec0086_FR014_AnEndpointOfTheHost_ThatResolvesTheHandlerByItsType_IsRefused() {
        await using var host = OperationEntryHost.Start();
        await using var scope = host.Services.CreateDispatchScope(OperationEntryHost.Caller(Holder));

        var refused = await scope.ServiceProvider.GetRequiredService<IHandler<WritePage.Command, Result<string>>>()
            .HandleAsync(new WritePage.Command("1"), Ct);

        host.ShouldHaveRefused(nameof(WritePage), refused.Error);
    }

    [Fact]
    public async Task Spec0086_FR016_AHandlerThatIsNoOperationAndAnswersNoResult_ReachedByACaller_ThrowsNamingIt() {
        await using var host = OperationEntryHost.Start();
        await using var scope = host.Services.CreateDispatchScope(OperationEntryHost.Caller(Holder));
        var handler = scope.ServiceProvider.GetRequiredService<IHandler<CountPages.Query, int>>();

        var call = async () => await handler.HandleAsync(new CountPages.Query(), Ct);

        (await call.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(typeof(CountPages).FullName!);
        host.Runs.Ran.Should().NotContain(nameof(CountPages));
    }
}
