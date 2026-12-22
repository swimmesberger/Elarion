namespace Elarion.Abstractions;

/// <summary>
/// Sets a handler's registration lifetime — the same vocabulary and semantics as <see cref="ServiceAttribute.Scope"/>.
/// It applies to any <see cref="IHandler{TRequest, TResponse}"/>, whether or not the handler is an
/// <see cref="OperationAttribute"/> operation: the lifetime is about the code, not about how a caller reaches it. A
/// handler without the attribute is <see cref="ServiceScope.Scoped"/> (one instance per dispatch scope, the classical
/// unit-of-work-per-message shape).
/// </summary>
/// <remarks>
/// <see cref="ServiceScope.Singleton"/> removes scope participation from the handler's dispatch entirely — the
/// low-allocation choice for high-rate messages (ADR-0066) — and is compile-time verified: every constructor
/// dependency must be provably singleton (<c>ELSG011</c>/<c>ELSG012</c>) and the pipeline must not attach
/// scope-dependent features such as transactions, idempotency, authorization, validation, caching, or auditing
/// (<c>ELSG013</c>). Per-caller log enrichment is unavailable on a singleton handler (its chain is built once from the
/// root provider); the span and execution metric remain.
/// </remarks>
/// <example>
/// <code>
/// [Operation, HandlerScope(ServiceScope.Singleton)]
/// public sealed class RecordReading(ReadingBuffer buffer) : IHandler&lt;RecordReading.Command, Result&lt;Unit&gt;&gt; { ... }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class)]
public sealed class HandlerScopeAttribute : Attribute {
    /// <summary>Creates the attribute with the handler's lifetime.</summary>
    /// <param name="scope">The lifetime the handler is registered with.</param>
    public HandlerScopeAttribute(ServiceScope scope) {
        Scope = scope;
    }

    /// <summary>The lifetime the handler is registered with.</summary>
    public ServiceScope Scope { get; }
}
