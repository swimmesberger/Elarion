namespace Elarion.Abstractions.Jobs;

/// <summary>
/// Tells a handler whether its scope runs a job, and which (ADR-0221). Inject it into any handler or service: outside a
/// job it answers <see cref="IsJob"/> <see langword="false"/>, so a handler that both a user and a job call can tell
/// the two apart, and a handler that injects it works without the jobs package.
/// </summary>
/// <remarks>
/// <para>
/// The scope of a job's run is the scope of its handler, so a handler that the job's handler calls in process sees the
/// same job.
/// </para>
/// <para>
/// The id is the same in every attempt of a job. A <c>[NoTransaction]</c> job runs at least once, so use the id as the
/// idempotency key towards another system: a payment provider that refuses a second charge under one key, a mail
/// service that drops a message id it has sent.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Job("payments.capture"), NoTransaction]
/// public sealed class Capture(IJobContext job, IPaymentProvider provider) : IHandler&lt;Capture.Command&gt; {
///     public async ValueTask&lt;Result&gt; HandleAsync(Command command, CancellationToken ct) {
///         await provider.CaptureAsync(command.PaymentId, idempotencyKey: job.JobId!.Value.ToString("N"), ct);
///         return Result.Success();
///     }
/// }
/// </code>
/// </example>
public interface IJobContext {
    /// <summary>Whether this scope runs a job.</summary>
    bool IsJob { get; }

    /// <summary>The id of the job this scope runs, the same in every attempt; <see langword="null"/> outside a job.</summary>
    Guid? JobId { get; }

    /// <summary>Which attempt this is, starting at 1 and counting interrupted runs; 0 outside a job.</summary>
    int Attempt { get; }
}
