using System.Diagnostics;
using System.Diagnostics.Metrics;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;

namespace Elarion.Diagnostics;

/// <summary>
/// Central OpenTelemetry-compatible instrumentation for opt-in handler execution tracing.
/// </summary>
/// <remarks>
/// The handler registration generator wraps every generated handler in a
/// <see cref="Pipeline.ObservabilityDecorator{TRequest,TResponse}"/>, but signals are collected only
/// when a host registers <see cref="ActivitySourceName"/> and <see cref="MeterName"/> with the OpenTelemetry
/// providers. Runtime packages do not depend on the OpenTelemetry SDK.
/// </remarks>
public static class HandlerTelemetry {
    /// <summary>The logical activity source name to register with OpenTelemetry tracing.</summary>
    public const string ActivitySourceName = "Elarion.Handlers";

    /// <summary>The logical meter name to register with OpenTelemetry metrics.</summary>
    public const string MeterName = "Elarion.Handlers";

    /// <summary>Shared activity source used by traced handler invocations.</summary>
    public static readonly ActivitySource Source = new(ActivitySourceName);

    private static readonly Meter MeterInstance = new(MeterName);

    // OTel semconv duration buckets (seconds). Without explicit advice the SDK's default
    // boundaries are millisecond-scaled and useless for second-valued histograms.
    private static readonly InstrumentAdvice<double> DurationAdvice = new() {
        HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10]
    };

    /// <summary>Counts traced handler executions by handler and outcome.</summary>
    public static readonly Counter<long> ExecutionCount =
        MeterInstance.CreateCounter<long>(
            "handler.execution.count",
            description: "Total number of traced handler executions");

    /// <summary>Records traced handler execution duration in seconds.</summary>
    public static readonly Histogram<double> ExecutionDuration =
        MeterInstance.CreateHistogram<double>(
            "handler.execution.duration",
            "s",
            "Duration of traced handler executions",
            advice: DurationAdvice);

    /// <summary>Counts authorization denials by handler and outcome (<c>unauthorized</c>/<c>forbidden</c>).</summary>
    public static readonly Counter<long> AuthorizationDeniedCount =
        MeterInstance.CreateCounter<long>(
            "handler.authorization.denied.count",
            description: "Total number of handler executions denied by the authorization gate");

    /// <summary>Counts handler executions short-circuited by a closed feature gate.</summary>
    public static readonly Counter<long> FeatureGateClosedCount =
        MeterInstance.CreateCounter<long>(
            "handler.feature_gate.closed.count",
            description: "Total number of handler executions short-circuited by a closed feature gate");

    /// <summary>Counts idempotency-key resolutions by request type and outcome.</summary>
    public static readonly Counter<long> IdempotencyCount =
        MeterInstance.CreateCounter<long>(
            "handler.idempotency.count",
            description: "Total number of idempotent handler executions by key outcome");

    /// <summary>
    /// Counts concurrency failures that ended a handler's unit of work (ADR-0138), by handler and kind
    /// (<c>elarion.concurrency.kind</c>: <c>stale_row</c>, <c>serialization_failure</c>, <c>deadlock</c>,
    /// <c>lock_not_available</c>), whether the framework's conflict or an application's translator answered.
    /// </summary>
    public static readonly Counter<long> ConcurrencyFailureCount =
        MeterInstance.CreateCounter<long>(
            "elarion.handler.concurrency_failures",
            description: "Total number of handler units of work ended by a concurrency failure");

    /// <summary>
    /// Counts the repeated runs of a command whose transaction the database aborted (ADR-0147), tagged with the handler
    /// and the <c>elarion.concurrency.kind</c> (<c>serialization_failure</c>, <c>deadlock</c>).
    /// </summary>
    public static readonly Counter<long> TransactionRetryCount =
        MeterInstance.CreateCounter<long>(
            "elarion.handler.transaction_retries",
            description: "Total number of repeated runs of handler units of work the database aborted");

    /// <summary>
    /// Counts the calls that a rate limit policy was asked about (ADR-0286), by <c>elarion.rate_limit.policy</c>,
    /// <c>elarion.operation</c> and <c>elarion.rate_limit.outcome</c> (<c>admitted</c>, <c>refused</c>). Never by caller.
    /// </summary>
    public static readonly Counter<long> RateLimitCount =
        MeterInstance.CreateCounter<long>(
            "elarion.rate_limit.calls",
            description: "Total number of calls of operations with a rate limit policy by outcome");

    /// <summary>
    /// Counts the calls under a former name of an operation (ADR-0315), by <c>elarion.operation</c>, the present name, and
    /// <c>elarion.operation.former_name</c>. A former name nobody calls any more may go.
    /// </summary>
    public static readonly Counter<long> FormerNameCount =
        MeterInstance.CreateCounter<long>(
            "elarion.operation.former_name_calls",
            description: "Total number of calls of operations under a former name");

    /// <summary>Records one call under a former name of an operation.</summary>
    public static void RecordFormerName(string operation, string formerName) {
        FormerNameCount.Add(1, new TagList {
            { "elarion.operation", operation },
            { "elarion.operation.former_name", formerName }
        });
    }

    /// <summary>Records one call a rate limit policy was asked about.</summary>
    public static void RecordRateLimit(string policy, string operation, bool admitted) {
        RateLimitCount.Add(1, new TagList {
            { "elarion.rate_limit.policy", policy },
            { "elarion.operation", operation },
            { "elarion.rate_limit.outcome", admitted ? "admitted" : "refused" }
        });
    }

    /// <summary>Records a traced handler execution metric tagged with bounded handler name and outcome.</summary>
    public static void RecordExecution(string handler, string outcome, TimeSpan elapsed) {
        var tags = new TagList {
            { "elarion.handler", handler },
            { "elarion.handler.outcome", outcome }
        };
        ExecutionCount.Add(1, tags);
        ExecutionDuration.Record(elapsed.TotalSeconds, tags);
    }

    /// <summary>
    /// The <c>elarion.authorization.outcome</c> tag value for a denial. Derived from the denial's
    /// <see cref="ErrorKind"/> rather than collapsed to "forbidden", because an
    /// <see cref="Abstractions.Authorization.IGlobalAuthorizationRule"/> chooses its own outcome kind — a rule
    /// that hides a resource answers <see cref="ErrorKind.NotFound"/>, and reporting that as "forbidden" would
    /// make the metric lie about what the caller received. <see cref="ErrorKind"/> is a closed enum mapped to
    /// constants here, so tag cardinality stays bounded and no string is allocated per denial.
    /// </summary>
    public static string AuthorizationOutcome(ErrorKind kind) {
        return kind switch {
            ErrorKind.Unauthorized => "unauthorized",
            ErrorKind.Forbidden => "forbidden",
            ErrorKind.NotFound => "not_found",
            ErrorKind.Conflict => "conflict",
            ErrorKind.Validation => "validation",
            ErrorKind.BusinessRule => "business_rule",
            ErrorKind.DecisionRequired => "decision_required",
            ErrorKind.RateLimited => "rate_limited",
            ErrorKind.Internal => "internal",
            _ => "forbidden"
        };
    }

    /// <summary>Records one authorization denial tagged with the bounded handler name and outcome.</summary>
    public static void RecordAuthorizationDenied(string handler, string outcome) {
        AuthorizationDeniedCount.Add(1, new TagList {
            { "elarion.handler", handler },
            { "elarion.authorization.outcome", outcome }
        });
    }

    /// <summary>Records one feature-gate short-circuit tagged with the bounded handler name.</summary>
    public static void RecordFeatureGateClosed(string handler) {
        FeatureGateClosedCount.Add(1, new TagList { { "elarion.handler", handler } });
    }

    /// <summary>The bounded <c>elarion.concurrency.kind</c> tag value of <paramref name="kind"/>.</summary>
    public static string ConcurrencyFailureKindTag(ConcurrencyFailureKind kind) {
        return kind switch {
            ConcurrencyFailureKind.StaleRow => "stale_row",
            ConcurrencyFailureKind.SerializationFailure => "serialization_failure",
            ConcurrencyFailureKind.Deadlock => "deadlock",
            _ => "lock_not_available"
        };
    }

    /// <summary>Records one concurrency failure tagged with the bounded handler name and kind tag.</summary>
    public static void RecordConcurrencyFailure(string handler, string kind) {
        ConcurrencyFailureCount.Add(1, new TagList {
            { "elarion.handler", handler },
            { "elarion.concurrency.kind", kind }
        });
    }

    /// <summary>Records one repeated run tagged with the bounded handler name and kind tag.</summary>
    public static void RecordTransactionRetry(string handler, string kind) {
        TransactionRetryCount.Add(1, new TagList {
            { "elarion.handler", handler },
            { "elarion.concurrency.kind", kind }
        });
    }

    /// <summary>Records one idempotency-key resolution tagged with the bounded request type name and outcome.</summary>
    public static void RecordIdempotency(string requestType, string outcome) {
        IdempotencyCount.Add(1, new TagList {
            { "elarion.handler.request_type", requestType },
            { "elarion.idempotency.outcome", outcome }
        });
    }
}
