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
/// Guards a handler that is no operation (it carries no <c>[Operation]</c>, ADR-0245): it runs only inside an
/// <see cref="ApplicationCall"/> — sent in process by an operation that admitted its caller or by its after-commit work,
/// run by the job worker, a schedule, a node timer, a workflow, a durable object, an actor's relay or the delivery of an
/// event — and is refused
/// with <see cref="AppError.Forbidden(string, string, object)"/> anywhere else. Such a handler has no permission, so
/// without this guard a caller that reaches it by its type (gRPC, a connection adapter, a custom transport, an endpoint
/// of the host) would run it unchecked. The generator attaches it in the authorization slot of every handler that is no
/// operation, whatever the host registers.
/// </summary>
/// <remarks>
/// The answer is the one a missing permission gives: the <see cref="AuthorizationOptions.ForbiddenMessageFormat"/>
/// message, with <see cref="Requirement"/> as its requirement. A warning in the category <c>Elarion.Authorization</c>
/// names the handler and the two ways out, and the denial is counted and tagged like every authorization denial. A
/// handler whose response cannot carry the refusal gets <see cref="ApplicationCallThrowingGuardDecorator{TRequest,TResponse}"/>.
/// </remarks>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TResponse">The response type.</typeparam>
/// <param name="inner">The next handler in the pipeline.</param>
/// <param name="metadata">The handler's compile-time facts.</param>
/// <param name="options">The authorization options, for the forbidden message; the default message without them.</param>
/// <param name="loggerFactory">Writes the warning of a refused call; none without it.</param>
public sealed class ApplicationCallGuardDecorator<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner,
    HandlerMetadata metadata,
    AuthorizationOptions? options = null,
    ILoggerFactory? loggerFactory = null
) : IHandler<TRequest, TResponse>
    where TResponse : IResultFailureFactory<TResponse> {
    /// <summary>The requirement a refused call names in the forbidden message.</summary>
    public const string Requirement = ApplicationCallGuard.Requirement;

    private readonly ILogger _logger = ApplicationCallGuard.Logger(loggerFactory);

    /// <inheritdoc />
    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        if (ApplicationCall.IsActive)
            return inner.HandleAsync(request, ct);

        ApplicationCallGuard.Refuse(_logger, metadata.HandlerType);
        var format = options?.ForbiddenMessageFormat ?? new AuthorizationOptions().ForbiddenMessageFormat;
        return ValueTask.FromResult(
            TResponse.Failure(AppError.Forbidden(string.Format(CultureInfo.InvariantCulture, format, Requirement))));
    }
}

/// <summary>
/// Guards a handler that is no operation and whose response cannot carry a refusal (it is not a <c>Result</c>): outside
/// an <see cref="ApplicationCall"/> it throws an <see cref="InvalidOperationException"/> that names the handler and the
/// two ways out, after the warning, the activity's outcome and the denial counter that
/// <see cref="ApplicationCallGuardDecorator{TRequest,TResponse}"/> writes (ADR-0245, point 6).
/// </summary>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TResponse">The response type.</typeparam>
/// <param name="inner">The next handler in the pipeline.</param>
/// <param name="metadata">The handler's compile-time facts.</param>
/// <param name="loggerFactory">Writes the warning of a refused call; none without it.</param>
public sealed class ApplicationCallThrowingGuardDecorator<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner,
    HandlerMetadata metadata,
    ILoggerFactory? loggerFactory = null
) : IHandler<TRequest, TResponse> {
    private readonly ILogger _logger = ApplicationCallGuard.Logger(loggerFactory);

    /// <inheritdoc />
    public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        if (ApplicationCall.IsActive)
            return inner.HandleAsync(request, ct);

        ApplicationCallGuard.Refuse(_logger, metadata.HandlerType);
        throw new InvalidOperationException(ApplicationCallGuard.Message(metadata.HandlerType));
    }
}

/// <summary>What every guard of a handler that is no operation does when it refuses a call.</summary>
internal static class ApplicationCallGuard {
    /// <summary>The category of the warning, the one of every authorization decision.</summary>
    public const string Category = "Elarion.Authorization";

    /// <summary>The requirement a refused call names in the forbidden message.</summary>
    public const string Requirement = "an operation";

    public static ILogger Logger(ILoggerFactory? loggerFactory) {
        return (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger(Category);
    }

    /// <summary>Writes the warning, tags the activity with the denied outcome and counts the denial.</summary>
    public static void Refuse(ILogger logger, Type handlerType) {
        logger.LogWarning(
            "Refused {Handler}: it is no operation, so it runs only inside an application call, and it was reached "
            + "outside one. Add [Operation] to it to let callers reach it, or send it inside an application call "
            + "(ApplicationCall.Begin() in code of the host that serves no caller).",
            handlerType.FullName);
        var outcome = HandlerTelemetry.AuthorizationOutcome(ErrorKind.Forbidden);
        Activity.Current?.SetTag("elarion.authorization.outcome", outcome);
        HandlerTelemetry.RecordAuthorizationDenied(handlerType.Name, outcome);
    }

    /// <summary>The message of the exception a handler that cannot carry the refusal throws.</summary>
    public static string Message(Type handlerType) {
        return $"Refused {handlerType.FullName}: it is no operation, so it runs only inside an application call, and it "
               + "was reached outside one. Add [Operation] to it to let callers reach it, or send it inside an "
               + "application call (ApplicationCall.Begin() in code of the host that serves no caller).";
    }
}
