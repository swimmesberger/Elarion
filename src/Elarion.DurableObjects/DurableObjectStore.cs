using Elarion.Jobs;
using Elarion.Sql;

namespace Elarion.DurableObjects;

/// <summary>What a call reads of an object's row: its state, its version and its alarm.</summary>
[SqlRecord("elarion_durable_objects")]
internal sealed partial record DurableObjectRow {
    /// <summary>The stored state's JSON text; <see langword="null"/> while only an alarm is set, or for a new row.</summary>
    public string? State { get; init; }

    /// <summary>How often the row was saved; 0 for the row a call inserted.</summary>
    public required long Version { get; init; }

    /// <summary>The time of the object's alarm, as the row keeps it.</summary>
    public DateTimeOffset? AlarmOnUtc { get; init; }
}

/// <summary>
/// The statements of the object table (spec 0074, plan "A turn" and "The alarm"), on PostgreSQL: the lock, the read, the
/// save and the delete of one object's row, and whether its alarm's job still waits or runs.
/// </summary>
internal static class DurableObjectStore {
    /// <summary>How often a call inserts the row of an object nobody saved and selects it again before it gives up.</summary>
    private const int LockRounds = 5;

    /// <summary>
    /// Locks the object's row for the open transaction and reads it (plan, step 3). An object without a row gets one, an
    /// empty one with version 0, inserted under the lock; a row another call inserted or deleted meanwhile is selected
    /// again. A wait is bounded by the transaction's <c>lock_timeout</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The row kept appearing and disappearing for <see cref="LockRounds"/> rounds.</exception>
    public static async Task<(DurableObjectRow Row, bool Inserted)> LockAsync(ISqlStatementSession session,
        DurableObjectId id, DateTimeOffset now, CancellationToken ct) {
        for (var round = 0; round < LockRounds; round++) {
            var row = await session.QueryFirstOrDefaultAsync<DurableObjectRow>(
                    $"""
                     SELECT state::text AS state, version, alarm_on_utc FROM elarion_durable_objects
                     WHERE tenant_id = {id.Tenant} AND name = {id.Name} AND key = {id.Key}
                     FOR UPDATE
                     """,
                    ct)
                .ConfigureAwait(false);
            if (row is not null) return (row, false);

            // Under read committed a conflict with a row another transaction inserted waits for its end, and then finds
            // the row (or none, when that transaction rolled back or deleted it): the next round selects it under its lock.
            var inserted = await session.ExecuteAsync(
                    $"""
                     INSERT INTO elarion_durable_objects (tenant_id, name, key, state, version, alarm_on_utc, updated_on_utc)
                     VALUES ({id.Tenant}, {id.Name}, {id.Key}, NULL, 0, NULL, {now})
                     ON CONFLICT DO NOTHING
                     """,
                    ct)
                .ConfigureAwait(false);
            if (inserted == 1) return (new DurableObjectRow { Version = 0 }, true);
        }

        throw new InvalidOperationException(
            $"The row of the durable object '{id.Name}' with key '{id.Key}' was inserted and deleted by other calls "
            + $"{LockRounds} times while this call tried to lock it. Try the call again.");
    }

    /// <summary>
    /// Locks the object's row for the open transaction and reads it, or answers <see langword="null"/> when the object has
    /// none: what an alarm's run does, which inserts nothing for an object that is gone.
    /// </summary>
    public static Task<DurableObjectRow?> LockExistingAsync(ISqlStatementSession session, DurableObjectId id,
        CancellationToken ct) {
        return session.QueryFirstOrDefaultAsync<DurableObjectRow>(
            $"""
             SELECT state::text AS state, version, alarm_on_utc FROM elarion_durable_objects
             WHERE tenant_id = {id.Tenant} AND name = {id.Name} AND key = {id.Key}
             FOR UPDATE
             """,
            ct);
    }

    /// <summary>
    /// Whether the job of the object's alarm still waits or runs (FR-023), asked after the lock, so it sees the job a call
    /// that held the object before committed: the select that waited for the lock re-reads the row, not its subqueries.
    /// </summary>
    public static Task<bool> AlarmLiveAsync(ISqlStatementSession session, DurableObjectId id, string alarmJob,
        CancellationToken ct) {
        var jobKey = id.AlarmJobKey;
        return session.QueryValueAsync<bool>(
            $"""
             SELECT EXISTS (
                 SELECT 1 FROM elarion_jobs
                 WHERE state = {JobStates.Waiting} AND single_waiting AND coalesce(tenant_id, '') = {id.Tenant}
                   AND name = {alarmJob} AND coalesce(job_key, '') = {jobKey}
             ) OR EXISTS (
                 SELECT 1 FROM elarion_jobs WHERE state = {JobStates.Running} AND job_key = {jobKey}
             )
             """,
            ct);
    }

    /// <summary>
    /// Reads the object's row without a lock and without waiting (FR-013): the state last committed, or the one the
    /// caller's transaction saved, with the alarm only when its job still waits or runs. One plain select.
    /// </summary>
    public static Task<DurableObjectRow?> ReadAsync(ISqlStatementSession session, DurableObjectId id, string alarmJob,
        CancellationToken ct) {
        var jobKey = id.AlarmJobKey;
        return session.QueryFirstOrDefaultAsync<DurableObjectRow>(
            $"""
             SELECT o.state::text AS state, o.version,
                 CASE WHEN o.alarm_on_utc IS NOT NULL AND (
                     EXISTS (
                         SELECT 1 FROM elarion_jobs j
                         WHERE j.state = {JobStates.Waiting} AND j.single_waiting AND coalesce(j.tenant_id, '') = {id.Tenant}
                           AND j.name = {alarmJob} AND coalesce(j.job_key, '') = {jobKey}
                     ) OR EXISTS (
                         SELECT 1 FROM elarion_jobs j WHERE j.state = {JobStates.Running} AND j.job_key = {jobKey}
                     )
                 ) THEN o.alarm_on_utc END AS alarm_on_utc
             FROM elarion_durable_objects o
             WHERE o.tenant_id = {id.Tenant} AND o.name = {id.Name} AND o.key = {id.Key}
             """,
            ct);
    }

    /// <summary>Writes the object's state and alarm into its locked row.</summary>
    public static Task<int> SaveAsync(ISqlStatementSession session, DurableObjectId id, string? state,
        DateTimeOffset? alarm, DateTimeOffset now, CancellationToken ct) {
        return session.ExecuteAsync(
            $"""
             UPDATE elarion_durable_objects
             SET state = {state}::json, version = version + 1, alarm_on_utc = {alarm}, updated_on_utc = {now}
             WHERE tenant_id = {id.Tenant} AND name = {id.Name} AND key = {id.Key}
             """,
            ct);
    }

    /// <summary>Deletes the object's locked row: its state and its alarm are empty (FR-018).</summary>
    public static Task<int> DeleteAsync(ISqlStatementSession session, DurableObjectId id, CancellationToken ct) {
        return session.ExecuteAsync(
            $"""
             DELETE FROM elarion_durable_objects
             WHERE tenant_id = {id.Tenant} AND name = {id.Name} AND key = {id.Key}
             """,
            ct);
    }
}

/// <summary>One object: its tenant (empty outside one), its class's stored name and its key's text.</summary>
internal readonly record struct DurableObjectId(string Tenant, string Name, string Key) {
    /// <summary>
    /// The key of the object's alarm job: unique across names and tenants, since the job store's index of running keys is
    /// global (ADR-0221). The tenant's length comes first, so no tenant and key run into another's.
    /// </summary>
    public string AlarmJobKey => $"{Name}:{Tenant.Length}:{Tenant}:{Key}";

    /// <summary>The key of the object's wait in memory (<see cref="DurableObjectGate"/>).</summary>
    public string GateKey => AlarmJobKey;
}
