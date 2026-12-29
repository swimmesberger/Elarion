using Elarion.Abstractions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Workflows;
using Elarion.AmbientTenant;
using Elarion.Sql;
using Elarion.Sql.Stores;
using Elarion.StoredErrorJson;
using Elarion.Workflows.Migrations;

namespace Elarion.Workflows;

/// <summary>
/// What everything that changes a run shares (spec 0083): the lock of its row, the message that makes it go on, and its
/// end. Every call but <see cref="FindMessagesAsync"/> runs in the open transaction of the scope's session.
/// </summary>
/// <remarks>
/// <para>
/// <b>One lock.</b> An advance, a signal, a cancel, a repair and the end of a step's job lock the run's row first and
/// change the run, its records and its messages after. What one of them decides from the row is therefore still true when
/// it commits.
/// </para>
/// <para>
/// <b>A run that has something to do has a message.</b> <see cref="WakeAsync"/> makes the waiting message of the run due, or
/// sends one when none waits, because an advance runs. That advance may have read the run before the change; the message
/// starts another one after it, as two messages of one key never run at the same time. So nothing has to be looked at
/// again when an advance ends, and nothing sent to a run is lost in between.
/// </para>
/// </remarks>
internal sealed class WorkflowRunStore(
    ISqlSession session,
    IQueueStore queue,
    WorkflowCatalog catalog,
    TimeProvider time,
    IServiceProvider services) {
    /// <summary>The time of a run that waits for no time.</summary>
    public static readonly DateTimeOffset Never = new(9999, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Whether the scope is on the application's own store, which has no runs (FR-007).</summary>
    public static bool IsOutsideTenant(IServiceProvider services) {
        return services.GetService(typeof(IStoreLoop)) is not null && TenantLabel.Read(services) is null;
    }

    /// <summary>
    /// Who is told of a run of <paramref name="tenantId"/> by a client event: the tenant of the store where each tenant has
    /// one; else the run's tenant and those in no tenant.
    /// </summary>
    public static (string? Tenant, bool NoTenant) AudienceOf(IServiceProvider services, string tenantId) {
        if (services.GetService(typeof(IStoreLoop)) is not null && TenantLabel.Read(services) is { } store) return (store, false);

        return (tenantId.Length == 0 ? null : tenantId, true);
    }

    /// <summary>
    /// Tells the pages that follow the run that it changed itself, not one of its steps (FR-046), once the transaction
    /// committed.
    /// </summary>
    public void Tell(Guid runId, string workflow, string tenantId, WorkflowRunState state) {
        if (services.GetService(typeof(WorkflowChangeFeed)) is not WorkflowChangeFeed { IsActive: true } changes) return;

        var (tenant, noTenant) = AudienceOf(services, tenantId);
        WorkflowsCommitted.AfterCommit(session, services, changes,
            new WorkflowChange(runId, workflow, Step: null, Position: null, State: null, state, tenant, noTenant));
    }

    /// <inheritdoc cref="Tell(Guid, string, string, WorkflowRunState)" />
    public void Tell(WorkflowRunHead run, WorkflowRunState state) => Tell(run.Id, run.Workflow, run.TenantId, state);

    /// <summary>Locks the row of the run and reads it; <see langword="null"/> when there is none.</summary>
    public async ValueTask<WorkflowRunHead?> LockAsync(Guid runId, CancellationToken ct) {
        // SQLite has one writer, which the open transaction is.
        var connection = await session.GetConnectionAsync(ct).ConfigureAwait(false);
        var hold = StoreDatabase.PostgreSqlOrSqlite(connection, WorkflowsMigrations.StoreName) == StoreProvider.PostgreSql
            ? SqlStatement.Verbatim(" FOR NO KEY UPDATE")
            : SqlStatement.Empty;
        return await session.QueryFirstOrDefaultAsync<WorkflowRunHead>(
                $"SELECT {WorkflowRunHead.Columns} FROM elarion_workflow_runs WHERE id = {runId}{hold}", ct)
            .ConfigureAwait(false);
    }

    /// <summary>Makes the run go on at once.</summary>
    public ValueTask WakeAsync(WorkflowRunHead run, CancellationToken ct) {
        return SendAsync(run, time.GetUtcNow(), ct);
    }

    /// <summary>
    /// Makes the run go on at <paramref name="dueAt"/>, or earlier when a message of it is due before. The message that waits
    /// already stays, and is brought forward.
    /// </summary>
    public async ValueTask SendAsync(WorkflowRunHead run, DateTimeOffset dueAt, CancellationToken ct) {
        using var tenant = Enter(run);
        await queue.EnqueueAsync(new StoredMessage {
            Id = Guid.CreateVersion7(),
            Name = NameOf(run),
            Key = KeyOf(run.Id),
            Body = "{}",
            DueAt = dueAt,
            OneWaiting = OneWaiting.Keep
        }, ct).ConfigureAwait(false);
    }

    /// <summary>What the queue knows of the messages of the run: one that waits, one that an advance handles, or both.</summary>
    public async ValueTask<IReadOnlyList<MessageInfo>> FindMessagesAsync(string workflow, Guid runId, CancellationToken ct) {
        return await queue.FindAsync(WorkflowCatalog.AdvanceNameOf(catalog.CurrentName(workflow)), KeyOf(runId), ct)
            .ConfigureAwait(false);
    }

    /// <summary>Ends the run, and tells (FR-046) and counts (FR-048) its end once the transaction committed.</summary>
    public async ValueTask EndAsync(WorkflowRunHead run, string state, AppError? error, bool undoIncomplete, CancellationToken ct) {
        await session.ExecuteAsync(
                $"""
                 UPDATE elarion_workflow_runs
                 SET state = {state}, ended_on_utc = {time.GetUtcNow()}, error = {(error is null ? null : StoredError.Write(error))},
                     undo_incomplete = {undoIncomplete}
                 WHERE id = {run.Id}
                 """, ct)
            .ConfigureAwait(false);
        Tell(run, WorkflowRunStates.Of(state));
        if (WorkflowTelemetry.Ended.Enabled)
            WorkflowsCommitted.AfterCommit(session, services, new WorkflowCount(catalog.CurrentName(run.Workflow), state));
    }

    /// <summary>
    /// The end of a message no advance saw to its end: its worker was lost three times, or its last failure could not be
    /// written by the advance itself. The run ends as failed; an end the run knows of changes nothing.
    /// </summary>
    public async ValueTask MessageEndedAsync(MessageEnd end, CancellationToken ct) {
        if (end.Outcome is not (MessageOutcome.Dead or MessageOutcome.WorkerLost)) return;
        if (await LockAsync(Guid.Parse(end.Key!), ct).ConfigureAwait(false) is not { IsOpen: true } run) return;

        var error = end.Outcome == MessageOutcome.WorkerLost
            ? AppError.Internal("The run ended because its worker died in an advance, again and again.", "workflow.worker_lost")
            : AppError.Internal(end.Error?.Message ?? "The advance of the run failed.", "workflow.advance_failed");
        await EndAsync(run, WorkflowRunStates.Failed, error, run.Undoing, ct).ConfigureAwait(false);
    }

    private string NameOf(WorkflowRunHead run) => WorkflowCatalog.AdvanceNameOf(catalog.CurrentName(run.Workflow));

    private static string KeyOf(Guid runId) => runId.ToString("D");

    // A run is advanced in its tenant, whoever sends the message: an operator in no tenant, or the sweep.
    private IDisposable? Enter(WorkflowRunHead run) {
        return TenantLabel.Enter(services, run.TenantId.Length == 0 ? null : run.TenantId);
    }
}

/// <summary>An advance found that its run belongs to another one now: its transaction rolls back, and it ends.</summary>
internal sealed class WorkflowTakenOverException(Guid runId)
    : Exception($"The workflow run {runId} is advanced by another worker now, or has ended.");
