using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Serialization;
using Elarion.Sql;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Jobs;

/// <summary>
/// The store's side of one run of a job (ADR-0221, spec 0082): it marks the job done in its handler's own transaction,
/// and stores the run's progress and state. Every write is guarded by the job's id, its worker and its attempt, so a run
/// that was taken over changes nothing.
/// </summary>
/// <remarks>
/// <para>
/// <b>Done.</b> One update of the job's row on the scope's SQL session, which the transaction of the handler holds, so
/// the job's database work and its end commit together. It carries the progress report the throttle held back.
/// </para>
/// <para>
/// <b>State.</b> Saved and loaded on the scope's SQL session: inside the transaction that is open there, so in a job that
/// runs in the command transaction the state commits or rolls back with the attempt, and committed at once on a session
/// without one. The save is one update of the job's row by its primary key; inside a transaction it holds the row until
/// that transaction ends. The load is one read of the one column by the primary key, made when the handler asks: the
/// claim never reads the state. A save that matches no row was taken over and throws <see cref="JobTakenOverException"/>,
/// as the completion does.
/// </para>
/// <para>
/// <b>Progress.</b> Never in the handler's transaction: it is seen while the job runs and stays when the attempt fails.
/// Throttled by <see cref="JobProgressReporter"/>, each write is one update by the primary key on a connection of its own
/// (a scope of the store's). It must never wait for the run's own transaction, which may wait for it: on PostgreSQL it
/// locks the row with <c>SKIP LOCKED</c> and writes nothing when the run's transaction holds it (after a save); on SQLite,
/// whose one writer is the open transaction, it writes nothing while the scope's session has one open. Either way the
/// report stays held back, for the next try or the end of the attempt.
/// </para>
/// </remarks>
internal sealed class SqlJobRun : IJobCompletion, IJobRunStore, IDisposable {
    private readonly ISqlSession _session;
    private readonly IServiceScopeFactory _scopes;
    private readonly StoreProvider _provider;
    private readonly JobTables _tables;
    private readonly Guid _jobId;
    private readonly string _jobName;
    private readonly Guid _workerId;
    private readonly int _attempt;
    private readonly TimeProvider _time;
    private readonly IElarionJsonSerialization _json;
    private readonly JobProgressReporter _progress;
    private readonly JobChangeFeed? _changes;
    private readonly JobChange? _running;

    // changes: where a written progress report is told (spec 0082, FR-028), null without client events; running: the
    // running job as its client event tells it, which a report changes.
    public SqlJobRun(
        ISqlSession session, IServiceScopeFactory scopes, StoreProvider provider, JobTables tables, Guid jobId,
        string jobName, Guid workerId, int attempt, TimeProvider time, IElarionJsonSerialization json, ILogger logger,
        JobChangeFeed? changes = null, JobChange? running = null) {
        _session = session;
        _scopes = scopes;
        _provider = provider;
        _tables = tables;
        _jobId = jobId;
        _jobName = jobName;
        _workerId = workerId;
        _attempt = attempt;
        _time = time;
        _json = json;
        _changes = changes;
        _running = running;
        _progress = new JobProgressReporter(time, IJobContext.ProgressInterval, WriteProgressAsync, logger);
    }

    /// <summary>The run's throttle, for tests.</summary>
    internal JobProgressReporter Progress => _progress;

    /// <summary>When the handler's transaction marked the job done, or <see langword="null"/>.</summary>
    public DateTimeOffset? CompletedAt { get; private set; }

    /// <summary>
    /// Whether the transaction that marked the job done may have left the next job of its ordered key blocked
    /// (<see cref="JobOrder.MayMiss"/>).
    /// </summary>
    public bool MayHaveMissedOrder { get; private set; }

    /// <summary>The run's latest progress report, written or held back, or <see langword="null"/>.</summary>
    public JobProgressValue? LatestProgress => _progress.Latest;

    /// <inheritdoc />
    public async ValueTask<bool> CompleteAsync(string? answer, CancellationToken ct) {
        var now = _time.GetUtcNow();
        var completed = await JobStatements.SucceedAsync(_session, _tables, _jobId, _workerId, _attempt, now, ct,
                _progress.Unwritten, answer)
            .ConfigureAwait(false);
        if (completed) {
            CompletedAt = now;
            MayHaveMissedOrder = JobOrder.MayMiss(_provider, _session.CurrentTransaction);
        }

        return completed;
    }

    /// <summary>Ends the run's reporting, and answers the report the end of the attempt writes.</summary>
    /// <inheritdoc />
    public async ValueTask<JobHold> HoldAsync(CancellationToken ct) {
        // A share lock on PostgreSQL: a takeover, which updates the row, waits until the transaction ended, and finds the
        // attempt changed only after what it wrote committed. SQLite has one writer, which the transaction is by its write.
        // A cancel request, the other write to a running row, waits for the transaction too, and is seen by the next hold.
        var hold = _provider == StoreProvider.PostgreSql ? SqlStatement.Verbatim(" FOR SHARE") : SqlStatement.Empty;
        var requested = await _session.QueryValueOrDefaultAsync<bool?>(
                $"""
                 SELECT cancel_requested FROM {_tables.Jobs}
                 WHERE id = {_jobId} AND worker_id = {_workerId} AND attempt = {_attempt} AND state = {JobStates.Running}{hold}
                 """,
                ct)
            .ConfigureAwait(false);
        return requested switch {
            null => JobHold.TakenOver,
            true => JobHold.StopRequested,
            false => JobHold.Held
        };
    }

    public JobProgressValue? CloseProgress() {
        return _progress.Close();
    }

    /// <inheritdoc />
    public ValueTask ReportAsync(int? percent, string? text, CancellationToken ct) {
        return _progress.ReportAsync(percent, text, ct);
    }

    /// <inheritdoc />
    public async ValueTask SaveAsync<T>(T state, CancellationToken ct) where T : class {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, TypeInfo<T>("save"));
        if (bytes.Length > IJobContext.MaxStateBytes)
            throw new ArgumentException(
                $"The state of the job '{_jobName}' is {bytes.Length.ToString("N0", CultureInfo.InvariantCulture)} bytes "
                + $"as JSON, over the limit of {IJobContext.MaxStateBytes.ToString("N0", CultureInfo.InvariantCulture)} "
                + "bytes (64 KB); nothing was saved. Keep a cursor in the state, such as the last page done, and the "
                + "results in the application's tables.", nameof(state));

        var text = Encoding.UTF8.GetString(bytes);
        var updated = await _session.ExecuteAsync(
                $"""
                 UPDATE {_tables.Jobs} SET saved_state = {text}
                 WHERE id = {_jobId} AND worker_id = {_workerId} AND attempt = {_attempt} AND state = {JobStates.Running}
                 """,
                ct)
            .ConfigureAwait(false);
        if (updated == 0) throw new JobTakenOverException(_jobId, _attempt);
    }

    /// <inheritdoc />
    public async ValueTask<T?> LoadAsync<T>(CancellationToken ct) where T : class {
        var info = TypeInfo<T>("load");
        var text = await _session.QueryValueOrDefaultAsync<string?>(
                $"SELECT saved_state FROM {_tables.Jobs} WHERE id = {_jobId}", ct)
            .ConfigureAwait(false);
        return text is null ? null : JsonSerializer.Deserialize(text, info);
    }

    /// <inheritdoc />
    public void Dispose() {
        _progress.Dispose();
    }

    // The application's metadata, as a command's: no reflection, and an error that names the job when there is none.
    private JsonTypeInfo<T> TypeInfo<T>(string what) {
        try {
            return _json.GetTypeInfo<T>();
        }
        catch (InvalidOperationException ex) {
            throw new InvalidOperationException(
                $"The job '{_jobName}' cannot {what} its state as '{typeof(T).FullName}': {ex.Message}", ex);
        }
    }

    private async Task<bool> WriteProgressAsync(JobProgressValue progress, CancellationToken ct) {
        // SQLite has one writer: while the run's own transaction is open, a write on another connection waits for it, and
        // the run may be waiting for this write.
        if (_provider == StoreProvider.Sqlite && _session.CurrentTransaction is not null) return false;

        await using var scope = _scopes.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var row = _provider == StoreProvider.PostgreSql
            // The row the run's own transaction holds after a save is skipped, never waited for.
            ? new SqlStatement(
                $"""
                 (SELECT id FROM {_tables.Jobs}
                  WHERE id = {_jobId} AND worker_id = {_workerId} AND attempt = {_attempt} AND state = {JobStates.Running}
                  FOR NO KEY UPDATE SKIP LOCKED)
                 """)
            : new SqlStatement(
                $"{_jobId} AND worker_id = {_workerId} AND attempt = {_attempt} AND state = {JobStates.Running}");
        var written = await session.ExecuteAsync(
                $"""
                 UPDATE {_tables.Jobs}
                 SET progress_percent = {progress.Percent}, progress_text = {progress.Text},
                     progress_on_utc = {progress.ReportedAt}
                 WHERE id = {row}
                 """,
                ct)
            .ConfigureAwait(false) == 1;
        // Spec 0082, FR-028: the write committed on a connection of its own.
        if (written && _running is not null) _changes?.Changed(_running with { Progress = progress });
        return written;
    }
}
