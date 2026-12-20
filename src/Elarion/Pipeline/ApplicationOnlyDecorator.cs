using System.Diagnostics;
using System.Globalization;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Pipeline;
using Elarion.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Pipeline;

/// <summary>
/// Guards an application-only handler (<c>[ApplicationOnly]</c>, or a <c>[Job]</c>'s handler): it runs only inside an
/// <see cref="ApplicationCall"/> — sent in process by an admitted handler, an event consumer, the job worker, a workflow,
/// a durable object or a node timer — and is refused with <see cref="AppError.Forbidden(string, string, object)"/>
/// anywhere else. Such a handler has no implicit permission (ADR-0141), so without this guard a caller that reaches it
/// by type (gRPC, a custom transport, an endpoint of the application) would run it unchecked.
/// </summary>
/// <remarks>
/// The answer is the one a missing permission gives: the <see cref="AuthorizationOptions.ForbiddenMessageFormat"/>
/// message, with <c>application-only</c> as its requirement. A warning names the handler for operators, and the denial
/// is counted and tagged like every authorization denial.
/// </remarks>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TResponse">The response type.</typeparam>
/// <param name="inner">The next handler in the pipeline.</param>
/// <param name="metadata">The handler's compile-time facts.</param>
/// <param name="options">The authorization options, for the forbidden message; the default message without them.</param>
/// <param name="loggerFactory">Writes the warning of a refused call; none without it.</param>
public sealed class ApplicationOnlyDecorator<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner,
    HandlerMetadata metadata,
    AuthorizationOptions? options = null,
    ILoggerFactory? loggerFactory = null
) : IHandler<TRequest, TResponse>
    where TResponse : IResultFailureFactory<TResponse> {
    /// <summary>The requirement a refused call names in the forbidden message and the log.</summary>
    public const string Requirement = "application-only";

    private readonly ILogger _logger =
        (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger("Elarion.Authorization");

    /// <inheritdoc />
    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        if (ApplicationCall.IsActive)
            return inner.HandleAsync(request, ct);

        _logger.LogWarning(
            "Refused {Handler}: it is application-only ([ApplicationOnly] or [Job]) and runs only when the application "
            + "sends it, but it was invoked outside an application call.",
            metadata.HandlerType.FullName);
        var outcome = HandlerTelemetry.AuthorizationOutcome(ErrorKind.Forbidden);
        Activity.Current?.SetTag("elarion.authorization.outcome", outcome);
        HandlerTelemetry.RecordAuthorizationDenied(metadata.HandlerType.Name, outcome);
        var format = options?.ForbiddenMessageFormat ?? new AuthorizationOptions().ForbiddenMessageFormat;
        return ValueTask.FromResult(
            TResponse.Failure(AppError.Forbidden(string.Format(CultureInfo.InvariantCulture, format, Requirement))));
    }
}
