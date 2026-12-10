namespace Elarion.Abstractions.Pipeline;

/// <summary>
/// A named place between the fixed stages of the handler pipeline where an application decorator runs
/// (<see cref="HandlerDecoratorAttribute"/>, ADR-0146). The framework's stages keep their order; a slot only says on
/// which side of them a decorator sits.
/// </summary>
/// <remarks>
/// The handler pipeline, outermost first: observability, after-commit work, the audit outcome observer,
/// <see cref="Outer"/>, authorization, visibility, the feature gate, validation, <see cref="Admitted"/>, cache
/// invalidation, resilience, idempotency, preview, the transaction, <see cref="Inner"/>, the audit success recorder,
/// the cache, upload limits, the handler. Each framework stage attaches only when its trigger applies; a slot with no
/// decorator costs nothing. A stream handler has <see cref="Outer"/> outside its authorization, and
/// <see cref="Admitted"/> and <see cref="Inner"/> next to the handler, since a stream has no unit of work.
/// </remarks>
public enum PipelineSlot {
    /// <summary>
    /// Outside authorization: every call passes, a refused one included. Inside tracing and the audit outcome
    /// observer, so a decorator here is traced. For logging, a request context, a rate limit per caller.
    /// </summary>
    Outer,

    /// <summary>
    /// After every check passed (authorization, the feature gate, validation), before anything runs: outside cache
    /// invalidation, resilience, idempotency, preview and the transaction, so a resilience retry does not repeat it.
    /// For work a call may only do once it is admitted, such as a throttle.
    /// </summary>
    Admitted,

    /// <summary>
    /// Inside the unit of work: the transaction (or the idempotency or preview stage that owns it) is open, so what a
    /// decorator here writes commits and rolls back with the handler, and a repeated run of the transaction repeats
    /// it. Outside the audit success recorder and the cache. For a statement every write of a command needs, such as a
    /// tenant setting or a longer command timeout.
    /// </summary>
    Inner
}
