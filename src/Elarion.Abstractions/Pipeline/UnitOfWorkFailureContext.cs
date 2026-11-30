namespace Elarion.Abstractions.Pipeline;

/// <summary>
/// What an <see cref="IUnitOfWorkFailureTranslator"/> is asked about: the exception that ended a framework-owned unit of
/// work, and the handler whose unit of work it ended.
/// </summary>
/// <remarks>
/// <see cref="Handler"/> lets a translator answer for some handlers only — one module's, or those carrying a marker
/// attribute — and return <see langword="null"/> for every other, so they keep the default answer. It is the outermost
/// handler of the unit of work: a nested handler joins that unit of work and does not end it.
/// </remarks>
public sealed record UnitOfWorkFailureContext {
    /// <summary>The exception the handler or the commit threw (often wrapping the provider's).</summary>
    public required Exception Exception { get; init; }

    /// <summary>The handler whose unit of work the exception ended: its type, request type and attributes.</summary>
    public required HandlerMetadata Handler { get; init; }
}
