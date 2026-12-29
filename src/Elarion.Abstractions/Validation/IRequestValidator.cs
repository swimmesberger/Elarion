using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Validation;

/// <summary>
/// The request-validation seam: validates a request's declarative shape constraints (ADR-0027) and reports
/// the violations keyed by wire-named field path. The framework's
/// <c>ValidationDecorator&lt;TRequest, TResponse&gt;</c> calls this before the request reaches
/// caching, the pipeline, or the transaction.
/// </summary>
/// <remarks>
/// Implementation-neutral by design (the same seam/impl split as caching and resilience, ADR-0017): the
/// default implementation over <c>Microsoft.Extensions.Validation</c> lives in the opt-in
/// <c>Elarion.Validation</c> package, and a host can replace it wholesale without touching any handler.
/// </remarks>
[UsesCapability(ElarionCapability.Validation)]
public interface IRequestValidator {
    /// <summary>
    /// Validates <paramref name="request"/> against the validation metadata registered for
    /// <paramref name="requestType"/>.
    /// </summary>
    /// <param name="requestType">The request's declared type (the handler's <c>TRequest</c>).</param>
    /// <param name="request">The request instance to validate.</param>
    /// <param name="cancellationToken">Cancels the validation.</param>
    /// <returns>
    /// <see langword="null"/> when the request is valid — including when <paramref name="requestType"/> has no
    /// validation metadata at all — otherwise the field-keyed violations.
    /// </returns>
    ValueTask<RequestValidationErrors?> ValidateAsync(Type requestType, object request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Whether this validator holds validation metadata for <paramref name="type"/>: a handler request or a
    /// <see cref="ValidationRootAttribute"/> type of an enabled module that carries validation attributes.
    /// </summary>
    /// <param name="type">The type to ask about.</param>
    /// <returns>
    /// <see langword="true"/> when <see cref="ValidateAsync"/> checks <paramref name="type"/>; <see langword="false"/>
    /// when it would answer "valid" without checking anything — the type has no validation attributes, or its
    /// module is disabled, or no metadata for it was registered.
    /// </returns>
    /// <remarks>
    /// A caller that validates a type outside a handler request asks this first, so a missing registration fails
    /// loudly instead of passing every value. There is deliberately no default implementation: answering
    /// <see langword="true"/> without knowing would fail open.
    /// </remarks>
    bool HasMetadata(Type type);
}
