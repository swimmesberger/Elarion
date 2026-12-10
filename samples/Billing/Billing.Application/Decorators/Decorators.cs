using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.Logging;

namespace Billing.Application.Decorators;

/// <summary>
/// Logs every operation of this assembly. It lives outside every module's namespace, so it wraps the handlers of all
/// of them; the <see cref="PipelineSlot.Outer"/> slot puts it inside tracing and outside authorization, so a refused
/// call is logged too.
/// </summary>
[HandlerDecorator(PipelineSlot.Outer)]
public sealed class LoggingDecorator<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner,
    ILogger<LoggingDecorator<TRequest, TResponse>> logger
) : IHandler<TRequest, TResponse> {
    public async ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        logger.LogInformation("Handling {Request}", typeof(TRequest).DeclaringType?.Name ?? typeof(TRequest).Name);
        return await inner.HandleAsync(request, ct);
    }
}

// The transaction is a stage of the pipeline (ADR-0146), not a decorator the application lists: every command gets
// one when the host registers a unit of work, here the SQL session of AddElarionPostgreSql, which BillingDbContext
// joins through AddElarionDbContext. A command that needs none says [NoTransaction].
//
// Validation is a stage too (ADR-0027): wire-shape rules are DataAnnotations on the request DTOs, and the generator
// attaches Elarion.Pipeline.ValidationDecorator (over the IRequestValidator seam) for any handler whose request
// carries them. The host enables enforcement with AddElarionValidation(); business rules (cross-field,
// async/database-backed) live in the handlers themselves.
