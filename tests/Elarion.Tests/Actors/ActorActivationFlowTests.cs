using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Actors;
using Elarion.Actors.Diagnostics;
using Elarion.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Actors;

/// <summary>
/// Spec 0086, FR-042: an activation's loop is the actor's own and serves every later caller, so it starts on an empty
/// execution context, never on the one of the code that happened to reach the actor first. What a turn needs of its
/// caller travels with the call. That its turns still run inside an application call, whatever flow reached the actor,
/// is <see cref="ActorApplicationCallTests"/>.
/// </summary>
public sealed class ActorActivationFlowTests {
    private static readonly AsyncLocal<string?> CallerValue = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0086_FR042_AnActorFirstReachedOnAFlow_ReadsNothingOfThatFlowInItsTurns() {
        await using var provider = CreateProvider();
        var probe = provider.GetRequiredService<IActorSystem>().Get<IProbe>("flow-value");

        CallerValue.Value = "the code that reached the actor first";
        var firstTurn = await probe.ReadCallerValue(Ct);
        CallerValue.Value = null;
        var laterTurn = await probe.ReadCallerValue(Ct);

        firstTurn.Should().BeNull("a turn runs on the actor's loop, not on its caller's flow");
        laterTurn.Should().BeNull("the activation keeps nothing of the flow that started it");
    }

    [Fact]
    public async Task Spec0086_FR042_ATurnIsTracedUnderTheCallerThatSentIt() {
        using var collector = new ActivityCollector(ActorTelemetry.ActivitySourceName);
        await using var provider = CreateProvider();
        var probe = provider.GetRequiredService<IActorSystem>().Get<IProbe>("flow-trace");

        var (firstTrace, firstTurnTrace) = await CallInsideActivityAsync(probe, "first caller");
        var (secondTrace, secondTurnTrace) = await CallInsideActivityAsync(probe, "second caller");

        firstTurnTrace.Should().Be(firstTrace);
        secondTurnTrace.Should().Be(secondTrace);
    }

    [Fact]
    public async Task Spec0086_FR042_ATurnRunsUnderNoActivityOfTheCodeThatReachedTheActorFirst() {
        // No listener of the actor runtime: a turn has no span of its own, so what the application traces inside it
        // hangs under whatever activity the turn's flow holds.
        await using var provider = CreateProvider();
        var probe = provider.GetRequiredService<IActorSystem>().Get<IProbe>("flow-activity");

        var (firstTrace, _) = await CallInsideActivityAsync(probe, "first caller");
        var (_, secondTurnTrace) = await CallInsideActivityAsync(probe, "second caller");
        Activity.Current.Should().BeNull();
        var untracedTurnTrace = await probe.ReadTraceId(Ct);

        secondTurnTrace.Should().NotBe(firstTrace, "another caller's turn is no part of the first caller's trace");
        untracedTurnTrace.Should().NotBe(firstTrace, "a caller without an activity gets none of the first caller's");
    }

    private static async Task<(string CallerTrace, string? TurnTrace)> CallInsideActivityAsync(
        IProbe probe, string caller) {
        using var activity = new Activity(caller).Start();
        return (activity.TraceId.ToHexString(), await probe.ReadTraceId(Ct));
    }

    private static ServiceProvider CreateProvider() {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddElarionActorSystem();
        services.AddElarionActor(new ActorRegistration<ProbeActor, string, IProbe> {
            Name = "FlowProbe",
            Options = new ActorOptions(),
            Activator = static (_, _) => new ProbeActor(),
            Facade = static handle => new ProbeFacade(handle)
        });
        return services.BuildServiceProvider();
    }

    public interface IProbe : IActorFacade<string> {
        ValueTask<string?> ReadCallerValue(CancellationToken cancellationToken = default);

        ValueTask<string?> ReadTraceId(CancellationToken cancellationToken = default);
    }

    public sealed class ProbeActor {
        public async Task<string?> ReadCallerValue() {
            await Task.Yield();
            return CallerValue.Value;
        }

        public async Task<string?> ReadTraceId() {
            await Task.Yield();
            return Activity.Current?.TraceId.ToHexString();
        }
    }

    private sealed class ProbeFacade(ActorHandle<ProbeActor> handle) : IProbe {
        public ValueTask<string?> ReadCallerValue(CancellationToken cancellationToken = default) {
            return handle.InvokeAsync(new ReadCallerValueItem(), cancellationToken);
        }

        public ValueTask<string?> ReadTraceId(CancellationToken cancellationToken = default) {
            return handle.InvokeAsync(new ReadTraceIdItem(), cancellationToken);
        }

        private sealed class ReadCallerValueItem : ActorWorkItem<ProbeActor, string?> {
            public override string MethodName => "ReadCallerValue";

            protected override async ValueTask<string?> InvokeAsync(
                ProbeActor actor, CancellationToken cancellationToken) {
                return await actor.ReadCallerValue().ConfigureAwait(false);
            }
        }

        private sealed class ReadTraceIdItem : ActorWorkItem<ProbeActor, string?> {
            public override string MethodName => "ReadTraceId";

            protected override async ValueTask<string?> InvokeAsync(
                ProbeActor actor, CancellationToken cancellationToken) {
                return await actor.ReadTraceId().ConfigureAwait(false);
            }
        }
    }
}
