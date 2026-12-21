using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Pipeline;
using Elarion.Tests.WayIn;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Authorization;

/// <summary>
/// Spec 0088, FR-006, FR-010 and FR-014: a transport calls an operation through its way in, and the way in checks who
/// may call wherever the call is made. Every call here is started inside an application call, where the handler's
/// pipeline does not ask who may call: a refusal of the stranger therefore says the transport resolved the way in, not
/// the handler. The pipelines are those the generators wrote for <see cref="WayInTestsModule"/>.
/// </summary>
public sealed class TransportsResolveTheWayInTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ClaimsPrincipal Holder = TwoRegistrationsTests.User("holder", "wayIn.guarded", "wayIn.feed");
    private static readonly ClaimsPrincipal Stranger = TwoRegistrationsTests.User("stranger");

    [Fact]
    public void Spec0088_FR010_ARouteByName_KeepsTheWayInItResolves() {
        Dispatcher().TryGetRoute("wayIn.guarded", out var route).Should().BeTrue();

        route.ServiceType.Should().Be(typeof(IOperation<Guarded.Command, Result<string>>));
    }

    [Fact]
    public async Task Spec0088_FR010_ADispatchByName_CallsTheWayIn_InsideAnApplicationCallToo() {
        await using var host = TwoRegistrationsTests.Start(out var stages, out _);
        var dispatcher = Dispatcher();
        await using var strangers = host.CreateDispatchScope(TwoRegistrationsTests.Caller(Stranger));
        await using var holders = host.CreateDispatchScope(TwoRegistrationsTests.Caller(Holder));
        using var call = ApplicationCall.Begin();

        var refused = await dispatcher.DispatchAsync("wayIn.guarded", new Guarded.Command(), strangers.ServiceProvider, Ct);
        var served = await dispatcher.DispatchAsync("wayIn.guarded", new Guarded.Command(), holders.ServiceProvider, Ct);

        refused.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        served.IsSuccess.Should().BeTrue();
        stages.Seen.Count(static entry => entry == "handler Guarded").Should().Be(1, "only the holder was admitted");
    }

    [Fact]
    public async Task Spec0088_FR010_TheOperationInvoker_CallsTheWayIn_InsideAnApplicationCallToo() {
        await using var host = TwoRegistrationsTests.Start(out var stages, out _);
        using var call = ApplicationCall.Begin();

        var refused = await OperationInvoker.InvokeAsync<Guarded.Command, string>(host, new Guarded.Command(),
            TwoRegistrationsTests.Caller(Stranger), Ct);

        refused.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        stages.Seen.Should().NotContain("handler Guarded");
    }

    [Fact]
    public async Task Spec0088_FR010_TheStreamInvoker_CallsTheWayIn_InsideAnApplicationCallToo() {
        await using var host = TwoRegistrationsTests.Start(out var stages, out _);
        using var call = ApplicationCall.Begin();

        var refused = await StreamOperationInvoker.InvokeAsync<Feed.Request, string>(host, new Feed.Request(),
            TwoRegistrationsTests.Caller(Stranger), Ct);

        refused.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        stages.Seen.Should().NotContain("handler Feed");
    }

    [Theory]
    [InlineData(ConnectionDispatchScopeMode.PerMessage)]
    [InlineData(ConnectionDispatchScopeMode.PerConnection)]
    public async Task Spec0088_FR010_TheConnectionInvoker_CallsTheWayIn_InsideAnApplicationCallToo(
        ConnectionDispatchScopeMode mode) {
        await using var host = TwoRegistrationsTests.Start(out var stages, out _);
        await using var invoker = new ConnectionOperationInvoker(host, OperationEntryHost.Connection(Stranger),
            new ConnectionOperationInvokerOptions { ScopeMode = mode });
        using var call = ApplicationCall.Begin();

        var refused = await invoker.InvokeAsync<Guarded.Command, string>(new Guarded.Command(), Ct);
        var refusedStream = await invoker.InvokeStreamAsync<Feed.Request, string>(new Feed.Request(), Ct);

        refused.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        refusedStream.Error!.Kind.Should().Be(ErrorKind.Forbidden);
        stages.Seen.Should().NotContain(["handler Guarded", "handler Feed"]);
    }

    // A gate is only asked by a transport, so it asks for a caller whoever asks it.
    [Fact]
    public async Task Spec0088_FR014_TheGate_IsEvaluatedForACaller_InsideAnApplicationCallToo() {
        await using var host = TwoRegistrationsTests.Start(out _, out _);
        await using var strangers = host.CreateDispatchScope(TwoRegistrationsTests.Caller(Stranger));
        await using var holders = host.CreateDispatchScope(TwoRegistrationsTests.Caller(Holder));
        using var call = ApplicationCall.Begin();

        var refused = await OperationGates.EvaluateAsync<Guarded.Command>(strangers.ServiceProvider, Ct);
        var admitted = await OperationGates.EvaluateAsync<Guarded.Command>(holders.ServiceProvider, Ct);

        refused!.Kind.Should().Be(ErrorKind.Forbidden);
        admitted.Should().BeNull();
    }

    private static OperationDispatcher Dispatcher() {
        return new OperationDispatcher().Map<Guarded.Command, string>("wayIn.guarded").Freeze();
    }
}
