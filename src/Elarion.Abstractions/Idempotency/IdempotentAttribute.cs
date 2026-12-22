namespace Elarion.Abstractions.Idempotency;

/// <summary>
/// Marks a command handler as idempotent: a retried or duplicated request carrying the same idempotency key
/// executes the operation at most once and replays the first result. Declarative, transport-neutral, and
/// provider-agnostic — the same shape as <c>[Cacheable]</c>/<c>[FeatureGate]</c>.
/// </summary>
/// <remarks>
/// The handler generator attaches the idempotency decorator when this attribute is present. The decorator owns
/// the unit-of-work transaction: it writes the key row atomically with the handler's business writes, lets a
/// database unique constraint reject a duplicate, and replays the stored result. Applies only to
/// <see cref="ICommand"/> handlers whose response can represent failure
/// (<see cref="IResultFailureFactory{TSelf}"/>).
/// </remarks>
/// <example>
/// <code>
/// [Idempotent]
/// public sealed class CreatePaymentHandler : IHandler&lt;CreatePaymentCommand, Result&lt;PaymentResponse&gt;&gt; { … }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class IdempotentAttribute : Attribute {
    /// <summary>
    /// The <see cref="RetentionHours"/> value that keeps a completed key permanently: it is never purged, so a retry
    /// replays however late it arrives.
    /// </summary>
    /// <remarks>
    /// Each permanent key keeps one row and one stored response for good. Use it when a late retry must still get
    /// the first answer rather than run the handler again (the handler's own state check would then decide).
    /// </remarks>
    public const int Permanent = -1;

    /// <summary>The largest finite <see cref="RetentionHours"/> (about 114 years); a longer one is <see cref="Permanent"/>.</summary>
    public const int MaxRetentionHours = 1_000_000;

    /// <summary>
    /// How long a completed key is retained and replayable, in hours: 1 to <see cref="MaxRetentionHours"/>, or
    /// <see cref="Permanent"/>. Default 24.
    /// </summary>
    public int RetentionHours { get; init; } = 24;

    /// <summary>
    /// Whether a request without an idempotency key is rejected with a 400. Default <see langword="true"/>
    /// (an idempotent endpoint always expects a key). Set <see langword="false"/> to run without idempotency
    /// when no key is supplied.
    /// </summary>
    public bool KeyRequired { get; init; } = true;

    /// <summary>Whether the key is scoped per user or globally. Default <see cref="IdempotencyScope.CurrentUser"/>.</summary>
    public IdempotencyScope Scope { get; init; } = IdempotencyScope.CurrentUser;

    /// <summary>
    /// Whether a request fingerprint is stored so reusing the key with a <em>different</em> request body is
    /// rejected (422). Default <see langword="true"/>.
    /// </summary>
    public bool Fingerprint { get; init; } = true;

    /// <summary>Behavior for a concurrent in-flight duplicate. Default <see cref="IdempotencyConflictBehavior.Conflict"/> (409).</summary>
    public IdempotencyConflictBehavior ConflictBehavior { get; init; } = IdempotencyConflictBehavior.Conflict;

    /// <summary>Whether definitive failures are stored and replayed. Default <see cref="IdempotencyFailureStorage.None"/>.</summary>
    public IdempotencyFailureStorage StoreFailures { get; init; } = IdempotencyFailureStorage.None;

    /// <summary>
    /// The key space this handler shares with every other handler that names the same operation; <see langword="null"/>
    /// (the default) gives each handler its own, discriminated by its request type (ADR-0126).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two commands that do one thing by two routes — finalising a draft directly, or by approving it — name one operation,
    /// so a key used with one replays through the other. The handlers of one operation must agree on what a replay
    /// returns and how a key is matched: the same success type, <see cref="Scope"/> and <see cref="Fingerprint"/>
    /// (<c>ELIDEM006</c> otherwise).
    /// </para>
    /// <para>
    /// The fingerprint is the hash of the request's JSON, so a retry through the other command matches only when both
    /// request types serialize alike; a request that differs is <c>idempotency.key_reused</c>, as it is within one
    /// handler.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// [Operation("invoices.finalise"), Idempotent(Operation = "invoices.finalise", Scope = IdempotencyScope.Global)]
    /// [Operation("invoices.approve"),  Idempotent(Operation = "invoices.finalise", Scope = IdempotencyScope.Global)]
    /// </code>
    /// </example>
    public string? Operation { get; init; }
}
