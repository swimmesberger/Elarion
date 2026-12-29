using AwesomeAssertions;
using Elarion.Actors;
using Elarion.Tests.Actors.Blocks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Actors;

/// <summary>Spec 0157, FR-015, and ADR-0323: the services a method takes as parameters come from a scope of the call.</summary>
public sealed class ActorServiceParameterTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0157_FR015_EachCall_HasOneScope_ThatEndsBeforeTheAnswer() {
        await using var provider = CreateProvider();
        var actor = provider.GetRequiredService<IActorSystem>().Get<ICallScopes>();

        var first = await actor.Both(Ct);
        var second = await actor.Both(Ct);

        first[0].Should().BeSameAs(first[1], "both parameters belong to one call");
        first[0].Should().NotBeSameAs(second[0], "the next call has a scope of its own");
        first.Concat(second).Should().OnlyContain(static scope => scope.HasEnded);
    }

    [Fact]
    public async Task Spec0157_FR015_InterleavedCalls_KeepTheirScopes_UntilEachOfThemEnds() {
        await using var provider = CreateProvider();
        var actor = provider.GetRequiredService<IActorSystem>().Get<ICallScopes>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var waiting = actor.WaitFor(gate.Task, Ct);
        var (inner, _) = await actor.WaitFor(Task.CompletedTask, Ct);
        inner.HasEnded.Should().BeTrue();
        gate.SetResult();

        var (outer, hadEnded) = await waiting;
        outer.Should().NotBeSameAs(inner);
        hadEnded.Should().BeFalse("the call that ended in between had another scope");
        outer.HasEnded.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0157_FR015_ACallThatFails_EndsItsScope_AndSaysWhy() {
        await using var provider = CreateProvider();
        var actor = provider.GetRequiredService<IActorSystem>().Get<ICallScopes>();
        var seen = new List<CallScope>();

        var fail = async () => await actor.Fail(seen, Ct);

        await fail.Should().ThrowAsync<InvalidOperationException>().WithMessage("the call failed");
        seen.Should().ContainSingle().Which.HasEnded.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0157_FR015_AServiceThatIsMissing_FailsTheCall_AndNotTheActor() {
        await using var provider = CreateProvider();
        var actor = provider.GetRequiredService<IActorSystem>().Get<ICallScopes>();
        await actor.Count(Ct);

        var need = async () => await actor.Need(Ct);

        await need.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{nameof(NotRegistered)}*");
        (await actor.Count(Ct)).Should().Be(2, "the actor kept what it had");
    }

    private static ServiceProvider CreateProvider() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<CallScope>();
        ActorTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
