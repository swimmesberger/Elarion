using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;

namespace Elarion.Sql.Tenancy;

/// <summary>
/// Hands a command out to every tenant (ADR-0224, spec 0070): a job across tenants enqueues it once in each active
/// tenant, where it runs as an ordinary job of that tenant, in its transaction and with its own retries. Scoped, like
/// <see cref="IJobs"/>; a host with a store per tenant or an instance per tenant offers it, as it offers
/// <see cref="ITenantLoop"/>, and a host with one database offers neither.
/// </summary>
/// <remarks>
/// <para>
/// Each tenant's job is enqueued with a <see cref="JobOptions.OnceKey"/> made of the id of the job that hands out and of
/// the command, so the call can run again: in a later attempt of that job, after a crash, or after an operator ran the
/// job again with <see cref="IJobs.RetryAsync"/>, a tenant that already got the command gets no second job while its
/// store keeps the first, whatever state that one is in. A different command is a hand-out of its own. Nobody has to
/// check whether a tenant was already done.
/// </para>
/// <para>
/// The command is compared as the job store writes it, with members in a fixed order: a dictionary's entries and a set's
/// elements do not depend on the order they were added in, a list's order is part of the command. A collection declared
/// as neither, such as <c>IEnumerable&lt;T&gt;</c> or <c>IReadOnlyCollection&lt;T&gt;</c>, is refused: declare it as a
/// list or a set. A command that holds the current time is a new one in every attempt; take the time from the command of
/// the job that hands out.
/// </para>
/// <para>
/// It throws outside a job across tenants (<c>[Job]</c> with <c>[OwnStore]</c>): without a job that starts again,
/// a crash would leave some tenants without their work. Where the work only reads, or builds one result over all
/// tenants, use <see cref="ITenantLoop"/> instead.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Job("prices.recalculateAll")]
/// [OwnStore]
/// [NoTransaction]
/// public sealed class RecalculateAll(ITenantJobs tenants) : IHandler&lt;RecalculateAll.Command&gt; {
///     public async ValueTask&lt;Result&gt; HandleAsync(Command command, CancellationToken ct) {
///         await tenants.EnqueueInEachAsync(new RecalculateTenant.Command(command.PriceListId), cancellationToken: ct);
///         return Result.Success();
///     }
/// }
///
/// [Job("prices.recalculateTenant")]                         // once in each tenant, in its transaction
/// public sealed class RecalculateTenant(ISqlSession sql) : IHandler&lt;RecalculateTenant.Command&gt; { … }
/// </code>
/// </example>
public interface ITenantJobs {
    /// <summary>
    /// Enqueues <paramref name="command"/> as a job in every active tenant, each in a scope of its own inside the tenant
    /// and outside any unit of work, so each tenant's job commits by itself. A tenant that fails does not stop the others;
    /// the call then throws and names it, and the next attempt of the job adds only what is missing.
    /// </summary>
    /// <param name="command">The command its <c>[Job]</c> handler runs in each tenant.</param>
    /// <param name="options">How many tenants at a time, when the tenants' jobs are due, and the queue they wait in.</param>
    /// <param name="cancellationToken">Cancels the hand-out: no further tenant starts, and the call throws.</param>
    /// <typeparam name="TCommand">
    /// The command type, whose handler declares <see cref="JobAttribute"/> and is a job of a tenant, not one across
    /// tenants.
    /// </typeparam>
    /// <returns>
    /// One entry per active tenant, by tenant id: the tenant's job, and whether this call created it
    /// (<see cref="EnqueueOutcome.Created"/>, or kept, replaced or merged into a job that waited) or an earlier hand-out of
    /// the same command did (<see cref="EnqueueOutcome.AlreadyEnqueued"/>).
    /// </returns>
    /// <exception cref="TenantJobsException">One or more tenants did not get their job; it names them.</exception>
    /// <exception cref="InvalidOperationException">
    /// The call runs outside a job across tenants; the command's job is itself one across tenants, or no composed handler
    /// with <c>[Job]</c> takes it; or the command holds a collection that is neither a list nor a set.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="options"/> name both a due time and a delay, or a queue the job does not declare; no tenant gets a
    /// job.
    /// </exception>
    Task<IReadOnlyList<TenantJob>> EnqueueInEachAsync<TCommand>(TCommand command, TenantJobsOptions? options = null,
        CancellationToken cancellationToken = default) where TCommand : class, ICommand;
}

/// <summary>How <see cref="ITenantJobs.EnqueueInEachAsync{TCommand}"/> hands out.</summary>
public sealed record TenantJobsOptions {
    /// <summary>How many tenants are enqueued at a time. At least one; the default is four.</summary>
    public int MaxConcurrency { get; init; } = 4;

    /// <summary>The time before which the tenants' jobs do not start; one in the past is due now.</summary>
    public DateTimeOffset? DueAt { get; init; }

    /// <summary>How long from each tenant's enqueue, on the application's clock, before its job may start.</summary>
    public TimeSpan? Delay { get; init; }

    /// <summary>
    /// The queue each tenant's job waits in, one its job declares (<see cref="JobOptions.Queue"/>, spec 0084);
    /// <see langword="null"/>, the default, is the job's <see cref="JobAttribute.Queue"/>. It is no part of the hand-out's
    /// once-key: a tenant that got the command from an earlier attempt keeps its job where it is.
    /// </summary>
    public string? Queue { get; init; }
}

/// <summary>The job one tenant got from <see cref="ITenantJobs.EnqueueInEachAsync{TCommand}"/>.</summary>
public sealed record TenantJob {
    /// <summary>The tenant.</summary>
    public required string TenantId { get; init; }

    /// <summary>
    /// The tenant's job, and what the enqueue did: <see cref="EnqueueOutcome.AlreadyEnqueued"/> when an earlier hand-out
    /// of the same command by the same job gave it.
    /// </summary>
    public required EnqueuedJob Job { get; init; }
}

/// <summary>
/// One or more tenants did not get their job from <see cref="ITenantJobs.EnqueueInEachAsync{TCommand}"/>; the others did.
/// Let the job across tenants fail with it: its next attempt hands out again, and only the tenants named here get a job.
/// </summary>
public sealed class TenantJobsException : Exception {
    /// <summary>Creates the exception.</summary>
    /// <param name="failed">The tenants that did not get their job, each with its exception.</param>
    /// <param name="enqueued">The tenants that got their job.</param>
    public TenantJobsException(IReadOnlyList<TenantRunResult> failed, IReadOnlyList<TenantJob> enqueued)
        : base(Describe(failed, enqueued), new AggregateException(failed.Select(static result => result.Error!))) {
        Failed = failed;
        Enqueued = enqueued;
    }

    /// <summary>The tenants that did not get their job, by tenant id, each with the exception its enqueue ended with.</summary>
    public IReadOnlyList<TenantRunResult> Failed { get; }

    /// <summary>The tenants that got their job.</summary>
    public IReadOnlyList<TenantJob> Enqueued { get; }

    // The job store keeps a failed attempt's error as the exception's type and message: the tenants and their reasons
    // belong in the message.
    private static string Describe(IReadOnlyList<TenantRunResult> failed, IReadOnlyList<TenantJob> enqueued) {
        ArgumentNullException.ThrowIfNull(failed);
        ArgumentNullException.ThrowIfNull(enqueued);
        if (failed.Count == 0 || failed.Any(static result => result.Error is null))
            throw new ArgumentException("Every failed tenant has its exception.", nameof(failed));

        return $"{failed.Count} of {failed.Count + enqueued.Count} tenants did not get their job: "
               + string.Join("; ", failed.Select(static result =>
                   $"'{result.TenantId}' ({result.Error!.GetType().Name}: {result.Error.Message})"))
               + ". The others did; the next attempt of the job hands out again, and only these get one.";
    }
}
