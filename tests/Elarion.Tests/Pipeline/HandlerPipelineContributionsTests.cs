using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Pipeline;

/// <summary>
/// How a handler's pipeline reaches the host's host-wide decorators (ADR-0146): one ask per handler and contributor,
/// none without a contributor.
/// </summary>
public sealed class HandlerPipelineContributionsTests {
    private static readonly HandlerMetadata Handler = new(typeof(Echo), typeof(string), typeof(string));

    [Fact]
    public void WithoutAContributor_ThereIsNoContribution() {
        HandlerPipelineContributionCache<string, string>? cache = null;
        using var services = new ServiceCollection().BuildServiceProvider();

        HandlerPipelineContributions.Resolve(services, Handler, ref cache).Should().BeNull();
        cache.Should().BeNull();
    }

    [Fact]
    public void TheContributorIsAskedOncePerHandler_AndItsAnswerKept_EvenWhenItIsNone() {
        HandlerPipelineContributionCache<string, string>? cache = null;
        var contributor = new CountingContributor(attaches: false);
        using var services = Provider(contributor);

        HandlerPipelineContributions.Resolve(services, Handler, ref cache).Should().BeNull();
        HandlerPipelineContributions.Resolve(services, Handler, ref cache).Should().BeNull();

        contributor.Asked.Should().Be(1);
    }

    [Fact]
    public void AnotherContributor_IsAskedAgain() {
        HandlerPipelineContributionCache<string, string>? cache = null;
        var first = new CountingContributor(attaches: true);
        var second = new CountingContributor(attaches: true);
        using var firstHost = Provider(first);
        using var secondHost = Provider(second);

        var fromFirst = HandlerPipelineContributions.Resolve(firstHost, Handler, ref cache);
        var fromSecond = HandlerPipelineContributions.Resolve(secondHost, Handler, ref cache);

        fromFirst.Should().NotBeNull().And.NotBeSameAs(fromSecond);
        (first.Asked, second.Asked).Should().Be((1, 1));
        first.LastHandler.Should().BeSameAs(Handler);
    }

    [Fact]
    public async Task TheContributionWrapsTheHandlerAtItsSlot_AndRecordsTheStep() {
        HandlerPipelineContributionCache<string, string>? cache = null;
        using var services = Provider(new CountingContributor(attaches: true));
        var contribution = HandlerPipelineContributions.Resolve(services, Handler, ref cache)!;
        var steps = new List<PipelineStep>();

        var untouched = contribution.Decorate(PipelineSlot.Inner, new Echo(), services, steps);
        var wrapped = contribution.Decorate(PipelineSlot.Outer, new Echo(), services, steps);

        untouched.Should().BeOfType<Echo>();
        (await wrapped.HandleAsync("x", TestContext.Current.CancellationToken)).Should().Be("[x]");
        steps.Should().ContainSingle().Which.Should().Be(new PipelineStep(typeof(Brackets<,>), true));
    }

    private static ServiceProvider Provider(IHandlerPipelineContributor contributor) {
        return new ServiceCollection().AddSingleton(contributor).BuildServiceProvider();
    }

    private sealed class Echo : IHandler<string, string> {
        public ValueTask<string> HandleAsync(string request, CancellationToken ct) => ValueTask.FromResult(request);
    }

    private sealed class Brackets<TRequest, TResponse>(IHandler<TRequest, TResponse> inner) : IHandler<TRequest, TResponse> {
        public async ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
            var response = await inner.HandleAsync(request, ct);
            return (TResponse)(object)$"[{response}]";
        }
    }

    // A hand-written stand-in for the contributor the bootstrapper generates: one decorator in the Outer slot.
    private sealed class CountingContributor(bool attaches) : IHandlerPipelineContributor {
        public int Asked { get; private set; }

        public HandlerMetadata? LastHandler { get; private set; }

        public IHandlerPipelineContribution<TRequest, TResponse>? Contribute<TRequest, TResponse>(HandlerMetadata handler) {
            Asked++;
            LastHandler = handler;
            return attaches ? new Contribution<TRequest, TResponse>() : null;
        }

        private sealed class Contribution<TRequest, TResponse> : IHandlerPipelineContribution<TRequest, TResponse> {
            public IHandler<TRequest, TResponse> Decorate(
                PipelineSlot slot, IHandler<TRequest, TResponse> handler, IServiceProvider services,
                ICollection<PipelineStep>? steps) {
                if (slot != PipelineSlot.Outer)
                    return handler;

                steps?.Add(new PipelineStep(typeof(Brackets<,>), true));
                return new Brackets<TRequest, TResponse>(handler);
            }
        }
    }
}
