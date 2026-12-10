using Elarion.Abstractions;
using Elarion.Abstractions.Scheduling;

namespace Billing.Application.Modules.Invoicing.Handlers;

/// <summary>Exposes the scheduler's in-memory state for a send job. Takes the stable <c>JobId</c> the
/// create handler returned (not a per-attempt <c>RunId</c>), so it reports the aggregate state —
/// <c>WaitingRetry</c> between attempts, <c>Succeeded</c> once delivered, <c>Failed</c> once retries
/// are exhausted. Requires the <c>invoices.sendStatus</c> permission (ADR-0141).</summary>
[Handler("invoices.sendStatus")]
public sealed class GetSendStatus(IJobSchedulerInspector scheduler)
    : IHandler<GetSendStatus.Query, Result<GetSendStatus.Response, SendJobNotTracked>> {
    public sealed record Query(Guid JobId) : IQuery;

    public sealed record Response(
        string Status,
        int Attempt,
        int MaxAttempts,
        DateTimeOffset? NextAttemptAt,
        string? LastError);

    public ValueTask<Result<Response, SendJobNotTracked>> HandleAsync(Query query, CancellationToken ct) {
        var state = scheduler.GetJob(query.JobId);
        Result<Response, SendJobNotTracked> result = state is null
            ? new SendJobNotTracked(query.JobId)
            : new Response(
                state.Status.ToString(), state.Attempt, state.MaxAttempts,
                state.NextAttemptDueTimeUtc, state.LastError);
        return ValueTask.FromResult(result);
    }
}

/// <summary>The scheduler tracks no send job with the id, in this process.</summary>
[DeclaredError("invoices.send_job_not_tracked", ErrorKind.NotFound, Message = "No such send job is currently tracked.")]
public sealed record SendJobNotTracked(Guid JobId);
