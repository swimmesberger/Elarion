using Elarion.Sql;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>A job as the store keeps it: a record, and a message while it waits or runs.</summary>
/// <param name="Id">The id of both.</param>
/// <param name="State"><c>waiting</c>, <c>running</c>, or the state it ended in.</param>
/// <param name="At">When it was enqueued and due.</param>
internal sealed record StoredJob(Guid Id, string State, DateTimeOffset At) {
    public string Name { get; init; } = "test.plain";
    public string? Key { get; init; }
    public string Queue { get; init; } = "default";
    public string Command { get; init; } = "{}";
    public DateTimeOffset? EndedAt { get; init; }
    public string? Error { get; init; }
    public string? TenantId { get; init; }

    /// <summary>Whether only one of its key waits.</summary>
    public bool OneWaiting { get; init; }

    public bool IsOpen => State is "waiting" or "running";
    public int Attempts => State == "waiting" ? 0 : 1;
}

/// <summary>Writes jobs in the state a node leaves them in, without running one.</summary>
internal static class StoredJobs {
    public static async Task AddAsync(ISqlStatementSession session, params IReadOnlyCollection<StoredJob> jobs) {
        var ct = TestContext.Current.CancellationToken;
        foreach (var some in jobs.Chunk(100)) {
            var open = some.Where(static job => job.IsOpen).ToArray();
            if (open.Length > 0)
                await session.ExecuteAsync(SqlStatement.Verbatim(
                    """
                    INSERT INTO elarion_queue_messages (id, name, queue, body, state, due_on_utc, attempt, losses, enqueued_on_utc,
                        key, order_continues, one_waiting, tenant_id)
                    VALUES
                    """) + Rows(open, static job => new SqlStatement(
                    $"""
                     ({job.Id}, {"job:" + job.Name}, {job.Queue}, {job.Command}, {job.State}, {job.At}, {job.Attempts}, 0, {job.At},
                      {(job.Key is null ? null : "job:" + job.Key)}, {false}, {job.OneWaiting}, {job.TenantId})
                     """)), ct);
            await session.ExecuteAsync(SqlStatement.Verbatim(
                """
                INSERT INTO elarion_jobs (id, name, job_key, queue, command, state, enqueued_on_utc, attempts, ended_on_utc, error,
                    tenant_id, holds_key)
                VALUES
                """) + Rows(some, static job => new SqlStatement(
                $"""
                 ({job.Id}, {job.Name}, {job.Key}, {job.Queue}, {job.Command}, {(job.IsOpen ? "open" : job.State)}, {job.At},
                  {(job.IsOpen ? 0 : job.Attempts)}, {(job.IsOpen ? (DateTimeOffset?)null : job.EndedAt ?? job.At)}, {job.Error}, {job.TenantId}, {false})
                 """)), ct);
        }
    }

    public static async Task AddAsync(JobTestHost host, params IReadOnlyCollection<StoredJob> jobs) {
        await using var scope = host.CreateScope();
        await AddAsync(scope.Session, jobs);
    }

    /// <summary>Ends a waiting job as if it had run.</summary>
    public static async Task EndAsync(JobTestHost host, Guid id, string state, string? error = null) {
        await host.ExecuteAsync($"DELETE FROM elarion_queue_messages WHERE id = {id}");
        await host.ExecuteAsync(
            $"UPDATE elarion_jobs SET state = {state}, attempts = 1, error = {error}, ended_on_utc = {DateTimeOffset.UtcNow} WHERE id = {id}");
    }

    private static SqlStatement Rows(IReadOnlyCollection<StoredJob> jobs, Func<StoredJob, SqlStatement> row) {
        var rows = SqlStatement.Empty;
        foreach (var job in jobs) {
            if (rows.Text.Length > 0) rows += SqlStatement.Verbatim(", ");
            rows += row(job);
        }

        return rows;
    }
}
