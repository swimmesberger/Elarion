namespace Elarion.Abstractions.Pipeline;

/// <summary>
/// The host's host-wide decorators (<see cref="HandlerDecoratorAttribute.HostWide"/>), offered to the pipeline of a
/// handler in an assembly that cannot see them (ADR-0146). The host's generated bootstrapper implements it and
/// registers it; nothing else does.
/// </summary>
/// <remarks>
/// The pipeline of a handler in a referenced assembly asks for the contributor once per container and handler, and
/// at each <see cref="PipelineSlot"/> lets the contribution wrap the handler. The generated implementation constructs
/// each decorator as a closed generic type, so the path stays free of reflection and trimming-safe.
/// </remarks>
public interface IHandlerPipelineContributor {
    /// <summary>
    /// The host-wide decorators that attach to the handler <paramref name="handler"/> describes, or
    /// <see langword="null"/> when none does. Called once per handler and contributor; the caller keeps the answer.
    /// </summary>
    IHandlerPipelineContribution<TRequest, TResponse>? Contribute<TRequest, TResponse>(HandlerMetadata handler);
}

/// <summary>The host-wide decorators that attach to one handler, by slot (ADR-0146).</summary>
/// <typeparam name="TRequest">The handler's request type.</typeparam>
/// <typeparam name="TResponse">The handler's response type.</typeparam>
public interface IHandlerPipelineContribution<TRequest, TResponse> {
    /// <summary>
    /// Wraps <paramref name="handler"/> in the decorators of <paramref name="slot"/>, the innermost first, and adds a
    /// step for each to <paramref name="steps"/> when it is not <see langword="null"/>.
    /// </summary>
    /// <param name="slot">The slot the pipeline has reached.</param>
    /// <param name="handler">The pipeline built so far.</param>
    /// <param name="services">The provider the pipeline resolves from, for the decorators' dependencies.</param>
    /// <param name="steps">The resolved-pipeline collector, or <see langword="null"/> once it was published.</param>
    IHandler<TRequest, TResponse> Decorate(
        PipelineSlot slot,
        IHandler<TRequest, TResponse> handler,
        IServiceProvider services,
        ICollection<PipelineStep>? steps);
}
