using Elarion.Abstractions.Pipeline;

namespace Elarion.Pipeline;

/// <summary>
/// How the generated pipeline of a handler in a referenced assembly reaches the host's host-wide decorators
/// (ADR-0146): it asks the container for the <see cref="IHandlerPipelineContributor"/> the host's bootstrapper
/// registered, and keeps the contribution for that handler, so <c>AppliesTo</c> runs once per handler, not per call.
/// </summary>
/// <remarks>
/// Called by generated code only. The answer is kept in a field of the handler's generated registration, next to the
/// contributor it came from: a process that composes another host (a test) asks that host's contributor again.
/// </remarks>
public static class HandlerPipelineContributions {
    /// <summary>
    /// The host-wide decorators that attach to the handler <paramref name="handler"/> describes, or
    /// <see langword="null"/> when the container has no contributor or none of its decorators attaches.
    /// </summary>
    /// <param name="services">The provider the pipeline is built from.</param>
    /// <param name="handler">The handler's generated metadata.</param>
    /// <param name="cache">The handler's field that keeps the last answer and the contributor that gave it.</param>
    public static IHandlerPipelineContribution<TRequest, TResponse>? Resolve<TRequest, TResponse>(
        IServiceProvider services,
        HandlerMetadata handler,
        ref HandlerPipelineContributionCache<TRequest, TResponse>? cache) {
        if (services.GetService(typeof(IHandlerPipelineContributor)) is not IHandlerPipelineContributor contributor)
            return null;

        var cached = Volatile.Read(ref cache);
        if (cached is not null && ReferenceEquals(cached.Contributor, contributor))
            return cached.Contribution;

        // Two first resolutions may both ask; they get the same answer, and either may stay.
        cached = new HandlerPipelineContributionCache<TRequest, TResponse>(
            contributor, contributor.Contribute<TRequest, TResponse>(handler));
        Volatile.Write(ref cache, cached);
        return cached.Contribution;
    }
}

/// <summary>A handler's kept answer from <see cref="HandlerPipelineContributions.Resolve{TRequest,TResponse}"/>.</summary>
/// <typeparam name="TRequest">The handler's request type.</typeparam>
/// <typeparam name="TResponse">The handler's response type.</typeparam>
public sealed class HandlerPipelineContributionCache<TRequest, TResponse> {
    internal HandlerPipelineContributionCache(
        IHandlerPipelineContributor contributor,
        IHandlerPipelineContribution<TRequest, TResponse>? contribution) {
        Contributor = contributor;
        Contribution = contribution;
    }

    internal IHandlerPipelineContributor Contributor { get; }

    internal IHandlerPipelineContribution<TRequest, TResponse>? Contribution { get; }
}
