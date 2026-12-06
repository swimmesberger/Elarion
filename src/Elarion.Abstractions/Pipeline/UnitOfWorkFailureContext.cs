namespace Elarion.Abstractions.Pipeline;

/// <summary>
/// What an <see cref="IUnitOfWorkFailureTranslator"/> is asked about: the exception that ended a framework-owned unit of
/// work, the handler whose unit of work it ended, and the kind of concurrency failure it is, if it is one.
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

    /// <summary>
    /// The kind of concurrency failure the exception is, as the <see cref="IConcurrencyFailureClassifier"/>s said, or
    /// <see langword="null"/> when it is none. A translator answers a kind without reading a provider's exception;
    /// when it returns <see langword="null"/> for a kind, the caller gets the framework's conflict for it (ADR-0138).
    /// </summary>
    public ConcurrencyFailureKind? ConcurrencyFailure { get; init; }
}
