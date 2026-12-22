using System.Diagnostics;
using System.Globalization;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Diagnostics;

namespace Elarion.Pipeline;

/// <summary>
/// What the framework's authorization decorators and guards answer and record when they refuse a call themselves,
/// rather than through the authorizer: the forbidden message, the denied outcome on the activity and the denial
/// counter, as for every authorization denial.
/// </summary>
internal static class AuthorizationRefusal {
    /// <summary>
    /// The requirement a decorator names when it was built with nothing to decide (no operation permission, no
    /// requirement on the handler, no resource rule): it refuses rather than admit every caller.
    /// </summary>
    public const string NothingToDecide = "an authorization requirement";

    private static readonly string DefaultForbiddenMessageFormat = new AuthorizationOptions().ForbiddenMessageFormat;

    /// <summary>The <c>forbidden</c> answer that names <paramref name="requirement"/> in the configured message.</summary>
    /// <param name="options">The authorization options; the default message without them.</param>
    /// <param name="requirement">What the caller did not meet.</param>
    public static AppError Forbidden(AuthorizationOptions? options, string requirement) {
        var format = options?.ForbiddenMessageFormat ?? DefaultForbiddenMessageFormat;
        return AppError.Forbidden(string.Format(CultureInfo.InvariantCulture, format, requirement));
    }

    /// <summary>Tags the activity with the denial's outcome and counts it for the handler.</summary>
    public static void Record(Type handlerType, ErrorKind kind) {
        // The outcome follows the denial's kind (a global rule may answer NotFound), and ErrorKind is a closed enum, so
        // the counter's cardinality stays bounded; no caller identity is logged.
        var outcome = HandlerTelemetry.AuthorizationOutcome(kind);
        Activity.Current?.SetTag("elarion.authorization.outcome", outcome);
        HandlerTelemetry.RecordAuthorizationDenied(handlerType.Name, outcome);
    }
}
