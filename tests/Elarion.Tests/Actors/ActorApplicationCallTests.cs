using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Actors;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Actors;

/// <summary>
/// Spec 0086, FR-019: an actor runs for the application. Its loop starts on an empty execution context (FR-042,
/// <see cref="ActorActivationFlowTests"/>), so it marks its whole activation itself: a transport's flow, which is
/// outside an application call, still activates an actor whose turns run inside one.
/// </summary>
public sealed class ActorApplicationCallTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0086_FR019_AnActorActivatedOutsideAnApplicationCall_RunsEveryTurnAsTheApplication() {
        await using var provider = CreateProvider();
        var probe = provider.GetRequiredService<IActorSystem>().Get<IProbe>("a");

        ApplicationCall.IsActive.Should().BeFalse();
        (await probe.InsideApplicationCall(Ct)).Should().BeTrue();
        (await probe.InsideApplicationCall(Ct)).Should().BeTrue();
        ApplicationCall.IsActive.Should().BeFalse("the caller's own state is untouched");
    }

    private static ServiceProvider CreateProvider() {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddElarionActorSystem();
        services.AddElarionActor(new ActorRegistration<ProbeActor, string, IProbe> {
            Name = "Probe",
            Options = new ActorOptions(),
            Activator = static (_, _) => new ProbeActor(),
            Facade = static handle => new ProbeFacade(handle)
        });
        return services.BuildServiceProvider();
    }

    public interface IProbe : IActorFacade<string> {
        ValueTask<bool> InsideApplicationCall(CancellationToken cancellationToken = default);
    }

    public sealed class ProbeActor {
        public async Task<bool> InsideApplicationCall() {
            await Task.Yield();
            return ApplicationCall.IsActive;
        }
    }

    private sealed class ProbeFacade(ActorHandle<ProbeActor> handle) : IProbe {
        public ValueTask<bool> InsideApplicationCall(CancellationToken cancellationToken = default) {
            return handle.InvokeAsync(new InsideItem(), cancellationToken);
        }

        private sealed class InsideItem : ActorWorkItem<ProbeActor, bool> {
            public override string MethodName => "InsideApplicationCall";

            protected override async ValueTask<bool> InvokeAsync(ProbeActor actor, CancellationToken cancellationToken) {
                return await actor.InsideApplicationCall().ConfigureAwait(false);
            }
        }
    }
}
