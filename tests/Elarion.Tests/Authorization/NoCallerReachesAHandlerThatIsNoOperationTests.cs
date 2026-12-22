using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Grpc;
using Elarion.Tests.Operations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// Spec 0086, scenario "A caller cannot reach a handler that is no operation" (FR-014 to FR-016), as spec 0088 keeps
/// it (FR-002, FR-010): a transport, gRPC, a connection or a custom transport, resolves the way in, which a handler
/// that is no operation has not, so it finds none and the handler does not run, and a route by name mapped to one stops
/// the host (FR-013); an endpoint of the host that resolves the handler by its type is the application, and it runs. The handlers are the generated pipelines of
/// <see cref="OperationEntryTestsModule"/>; the transports are the framework's.
/// </summary>
public sealed class NoCallerReachesAHandlerThatIsNoOperationTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A caller who holds every permission of the module: the refusal is not about a permission.
    private static readonly System.Security.Claims.ClaimsPrincipal Holder = OperationEntryHost.User("ed",
        ["entry.target", "entry.publish", "entry.tail", "entry.writePage", "entry.tailPages"], "Admin");

    [Fact]
    public async Task Spec0088_FR010_TheOperationInvoker_FindsNoWayInToAHandlerThatIsNoOperation() {
        await using var host = OperationEntryHost.Start();

        var call = async () => await OperationInvoker.InvokeAsync<WritePage.Command, string>(
            host.Services, new WritePage.Command("1"), OperationEntryHost.Caller(Holder), Ct);

        host.ShouldHaveFoundNoWayIn(nameof(WritePage), (await call.Should().ThrowAsync<Exception>()).Which);
    }

    [Fact]
    public async Task Spec0088_FR010_TheStreamInvoker_FindsNoWayInToAStreamHandlerThatIsNoOperation() {
        await using var host = OperationEntryHost.Start();

        var call = async () => await StreamOperationInvoker.InvokeAsync<TailPages.Request, string>(
            host.Services, new TailPages.Request(), OperationEntryHost.Caller(Holder), Ct);

        host.ShouldHaveFoundNoWayIn(nameof(TailPages), (await call.Should().ThrowAsync<Exception>()).Which);
    }

    [Fact]
    public async Task Spec0088_FR010_TheGrpcInvoker_FindsNoWayInToAHandlerThatIsNoOperation() {
        await using var host = OperationEntryHost.Start();
        var invoker = host.Services.GetRequiredService<GrpcOperationInvoker>();

        var call = async () => await invoker.InvokeUnaryAsync<WritePage.Command, string>(
            new WritePage.Command("1"), OperationEntryHost.GrpcCall(Holder, Ct));

        host.ShouldHaveFoundNoWayIn(nameof(WritePage), (await call.Should().ThrowAsync<Exception>()).Which);
    }

    [Fact]
    public async Task Spec0088_FR010_TheGrpcStreamInvoker_FindsNoWayInToAStreamHandlerThatIsNoOperation() {
        await using var host = OperationEntryHost.Start();
        var invoker = host.Services.GetRequiredService<GrpcStreamOperationInvoker>();

        var call = async () => await invoker.InvokeServerStreamingAsync<TailPages.Request, string>(
            new TailPages.Request(), OperationEntryHost.GrpcCall(Holder, Ct));

        host.ShouldHaveFoundNoWayIn(nameof(TailPages), (await call.Should().ThrowAsync<Exception>()).Which);
    }

    [Theory]
    [InlineData(ConnectionDispatchScopeMode.PerMessage)]
    [InlineData(ConnectionDispatchScopeMode.PerConnection)]
    public async Task Spec0088_FR010_TheConnectionInvoker_FindsNoWayInToAHandlerThatIsNoOperation(
        ConnectionDispatchScopeMode mode) {
        await using var host = OperationEntryHost.Start();
        await using var invoker = new ConnectionOperationInvoker(host.Services, OperationEntryHost.Connection(Holder),
            new ConnectionOperationInvokerOptions { ScopeMode = mode });

        var call = async () => await invoker.InvokeAsync<WritePage.Command, string>(new WritePage.Command("1"), Ct);

        host.ShouldHaveFoundNoWayIn(nameof(WritePage), (await call.Should().ThrowAsync<Exception>()).Which);
    }

    [Theory]
    [InlineData(ConnectionDispatchScopeMode.PerMessage)]
    [InlineData(ConnectionDispatchScopeMode.PerConnection)]
    public async Task Spec0088_FR010_TheConnectionInvoker_FindsNoWayInToAStreamHandlerThatIsNoOperation(
        ConnectionDispatchScopeMode mode) {
        await using var host = OperationEntryHost.Start();
        await using var invoker = new ConnectionOperationInvoker(host.Services, OperationEntryHost.Connection(Holder),
            new ConnectionOperationInvokerOptions { ScopeMode = mode });

        var call = async () => await invoker.InvokeStreamAsync<TailPages.Request, string>(new TailPages.Request(), Ct);

        host.ShouldHaveFoundNoWayIn(nameof(TailPages), (await call.Should().ThrowAsync<Exception>()).Which);
    }

    // A custom transport names the handler on a dispatcher of its own: the generated registration never maps a handler
    // that is no operation (spec 0086, FR-006), so this is the only way a dispatch by name names one.
    [Fact]
    public async Task Spec0088_FR010_ADispatchByName_OfACustomTransport_FindsNoWayInToAHandlerThatIsNoOperation() {
        await using var host = OperationEntryHost.Start();
        var dispatcher = new OperationDispatcher().Map<WritePage.Command, string>("custom.writePage").Freeze();
        await using var scope = host.Services.CreateDispatchScope(OperationEntryHost.Caller(Holder));

        var call = async () => await dispatcher.DispatchAsync("custom.writePage", new WritePage.Command("1"),
            scope.ServiceProvider, Ct);

        host.ShouldHaveFoundNoWayIn(nameof(WritePage), (await call.Should().ThrowAsync<Exception>()).Which);
    }

    [Theory]
    [InlineData(ConnectionDispatchScopeMode.PerMessage)]
    [InlineData(ConnectionDispatchScopeMode.PerConnection)]
    public async Task Spec0088_FR010_AConnectionsDispatchByName_FindsNoWayInToAHandlerThatIsNoOperation(
        ConnectionDispatchScopeMode mode) {
        await using var host = OperationEntryHost.Start();
        var dispatcher = new OperationDispatcher().Map<WritePage.Command, string>("custom.writePage").Freeze();
        await using var invoker = new ConnectionOperationInvoker(host.Services, OperationEntryHost.Connection(Holder),
            new ConnectionOperationInvokerOptions { ScopeMode = mode });

        var call = async () => await invoker.InvokeNamedAsync(dispatcher, "custom.writePage", new WritePage.Command("1"),
            Ct);

        host.ShouldHaveFoundNoWayIn(nameof(WritePage), (await call.Should().ThrowAsync<Exception>()).Which);
    }

    // A route by name mapped by hand to a handler that is no operation could serve no call: the host refuses to start.
    [Fact]
    public async Task Spec0088_FR013_ARouteByName_ToAHandlerThatIsNoOperation_StopsTheHost_NamingTheHandler() {
        await using var host = OperationEntryHost.Start(configure: static services => services.AddSingleton(
            new OperationDispatcher().Map<WritePage.Command, string>("custom.writePage").Freeze()));

        var gaps = Elarion.Hosting.ElarionStartCheck.RouteGaps(host.Services).ToList();

        gaps.Should().ContainSingle().Which.Should().Contain(nameof(WritePage)).And.Contain("'custom.writePage'")
            .And.Contain("[Operation(Transports = OperationTransports.None)]");
    }

    [Fact]
    public async Task Spec0088_FR013_ARouteByName_ToAnOperation_PassesTheStartCheck() {
        await using var host = OperationEntryHost.Start(configure: static services => services.AddSingleton(
            new OperationDispatcher().Map<Target.Command, string>("custom.target").Freeze()));

        Elarion.Hosting.ElarionStartCheck.RouteGaps(host.Services).Should().BeEmpty();
    }

    // An endpoint of the host that resolves the handler by its type is the application (ELAUTH021 warns on it): the
    // handler runs, and no caller is checked.
    [Fact]
    public async Task Spec0088_FR015_AnEndpointOfTheHost_ThatResolvesTheHandlerByItsType_RunsItAsTheApplication() {
        await using var host = OperationEntryHost.Start();
        await using var scope = host.Services.CreateDispatchScope(OperationEntryHost.Caller(OperationEntryHost.Anonymous));

        var ran = await scope.ServiceProvider.GetRequiredService<IHandler<WritePage.Command, Result<string>>>()
            .HandleAsync(new WritePage.Command("1"), Ct);

        ran.IsSuccess.Should().BeTrue();
        host.Runs.Ran.Should().Contain(nameof(WritePage));
    }

    [Fact]
    public async Task Spec0088_FR015_AHandlerThatIsNoOperationAndAnswersNoResult_RunsWhenTheApplicationResolvesIt() {
        await using var host = OperationEntryHost.Start();
        await using var scope = host.Services.CreateDispatchScope(OperationEntryHost.Caller(Holder));
        var handler = scope.ServiceProvider.GetRequiredService<IHandler<CountPages.Query, int>>();

        await handler.HandleAsync(new CountPages.Query(), Ct);

        host.Runs.Ran.Should().Contain(nameof(CountPages));
    }
}
