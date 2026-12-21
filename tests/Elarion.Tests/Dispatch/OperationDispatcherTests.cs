using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Dispatch;

/// <summary>
/// Unit tests for the transport-neutral named request/reply dispatcher (the bus): per-route transport-flag
/// filtering, DI-resolved and delegate-backed registration, dispatch, and the freeze contract.
/// </summary>
public sealed class OperationDispatcherTests {
    private sealed record Ping(string Value);

    private sealed record Pong(string Value);

    private sealed class PingHandler : IHandler<Ping, Result<Pong>> {
        public ValueTask<Result<Pong>> HandleAsync(Ping request, CancellationToken ct) {
            return ValueTask.FromResult<Result<Pong>>(new Pong($"pong:{request.Value}"));
        }
    }

    [Fact]
    public void TryGetRoute_RespectsTransportFlags() {
        var registry = new OperationDispatcher()
            .Map<Ping, Pong>("rpc.only", OperationTransports.Rpc)
            .Map<Ping, Pong>("mcp.only", OperationTransports.Mcp)
            .Map<Ping, Pong>("both", OperationTransports.All)
            .Freeze();

        registry.TryGetRoute("rpc.only", OperationTransports.Rpc, out _).Should().BeTrue();
        registry.TryGetRoute("rpc.only", OperationTransports.Mcp, out _).Should().BeFalse();
        registry.TryGetRoute("mcp.only", OperationTransports.Mcp, out _).Should().BeTrue();
        registry.TryGetRoute("mcp.only", OperationTransports.Rpc, out _).Should().BeFalse();
        registry.TryGetRoute("both", OperationTransports.Rpc, out _).Should().BeTrue();
        registry.TryGetRoute("both", OperationTransports.Mcp, out _).Should().BeTrue();
    }

    [Fact]
    public void RoutesFor_ReturnsOnlyTheFlaggedSubset() {
        var registry = new OperationDispatcher()
            .Map<Ping, Pong>("rpc.only", OperationTransports.Rpc)
            .Map<Ping, Pong>("mcp.only", OperationTransports.Mcp)
            .Map<Ping, Pong>("both", OperationTransports.All)
            .Freeze();

        registry.RoutesFor(OperationTransports.Rpc).Select(route => route.Name)
            .Should().BeEquivalentTo("rpc.only", "both");
        registry.RoutesFor(OperationTransports.Mcp).Select(route => route.Name)
            .Should().BeEquivalentTo("mcp.only", "both");
        registry.AllRoutes.Select(route => route.Name)
            .Should().BeEquivalentTo("rpc.only", "mcp.only", "both");
    }

    [Fact]
    public void ARouteOnNoTransport_IsOfferedByNoTransport() {
        // Spec 0086, FR-006: OperationTransports.None keeps an operation off every transport that routes by name.
        var registry = new OperationDispatcher()
            .Map<Ping, Pong>("quotes.get", OperationTransports.None)
            .Freeze();

        foreach (var transport in new[] {
                     OperationTransports.Rpc, OperationTransports.Mcp, OperationTransports.Connection,
                     OperationTransports.Agent, OperationTransports.All
                 }) {
            registry.TryGetRoute("quotes.get", transport, out _).Should().BeFalse();
            registry.RoutesFor(transport).Should().BeEmpty();
        }

        registry.AllRoutes.Should().ContainSingle(route => route.Name == "quotes.get");
    }

    [Fact]
    public async Task DispatchAsync_ResolvesDecoratedHandlerFromScope_AndBoxesResult() {
        var registry = new OperationDispatcher().Map<Ping, Pong>("ping").Freeze();
        using var provider = new ServiceCollection()
            .AddScoped<IHandler<Ping, Result<Pong>>, PingHandler>()
            .AddWayIn<Ping, Result<Pong>>()
            .BuildServiceProvider();
        using var scope = provider.CreateScope();

        var result = await registry.DispatchAsync(
            "ping", new Ping("hi"), scope.ServiceProvider, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().BeOfType<Pong>().Which.Value.Should().Be("pong:hi");
    }

    [Fact]
    public async Task DispatchAsync_UnknownName_ReturnsNotFound() {
        var registry = new OperationDispatcher().Map<Ping, Pong>("ping").Freeze();
        using var provider = new ServiceCollection().BuildServiceProvider();

        var result = await registry.DispatchAsync(
            "absent", new Ping("hi"), provider, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeFalse();
        result.Error.Kind.Should().Be(ErrorKind.NotFound);
    }

    [Fact]
    public async Task MapDelegate_RegistersDelegateBackedRoute_WithoutDependencyInjection() {
        var registry = new OperationDispatcher()
            .MapDelegate<Ping, Pong>(
                "echo",
                (request, _, _) => ValueTask.FromResult<Result<Pong>>(new Pong(request.Value)))
            .Freeze();
        using var provider = new ServiceCollection().BuildServiceProvider();

        var result = await registry.DispatchAsync(
            "echo", new Ping("raw"), provider, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().BeOfType<Pong>().Which.Value.Should().Be("raw");
    }

    [Fact]
    public void Reads_BeforeFreeze_Throw() {
        var registry = new OperationDispatcher().Map<Ping, Pong>("ping");

        var act = () => registry.TryGetRoute("ping", out _);

        act.Should().Throw<InvalidOperationException>().WithMessage("*Freeze()*");
    }

    [Fact]
    public void Map_AfterFreeze_Throws() {
        var registry = new OperationDispatcher().Map<Ping, Pong>("ping").Freeze();

        var act = () => registry.Map<Ping, Pong>("late");

        act.Should().Throw<InvalidOperationException>().WithMessage("*after Freeze()*");
    }

    [Fact]
    public void Map_DuplicateName_ThrowsInsteadOfSilentlyOverwriting() {
        var registry = new OperationDispatcher().Map<Ping, Pong>("dup");

        var act = () => registry.MapDelegate<Ping, Pong>(
            "dup", (request, _, _) => ValueTask.FromResult<Result<Pong>>(new Pong(request.Value)));

        act.Should().Throw<InvalidOperationException>().WithMessage("*already registered*");
    }
}
