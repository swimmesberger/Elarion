using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Jobs;
using Elarion.Jobs.Operations;
using Elarion.Sql;
using Microsoft.Extensions.Logging;

namespace Elarion.Jobs;

/// <summary>
/// The columns of a job that its client event carries (spec 0082, FR-029, FR-043): never the key, the last error, the
/// command or the saved state. A statement that changes jobs returns them when it has no row of the job in hand.
/// </summary>
[SqlRecord("elarion_jobs")]
internal sealed partial record JobChangeRow {
    [SqlKey]
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required string Queue { get; init; }

    public required string State { get; init; }

    public required int Attempt { get; init; }

    public string? TenantId { get; init; }

    public int? ProgressPercent { get; init; }

    public string? ProgressText { get; init; }

    public DateTimeOffset? ProgressOnUtc { get; init; }

    public DateTimeOffset? EndedOnUtc { get; init; }

    /// <summary>The columns, for a <c>SELECT</c> or a <c>RETURNING</c>.</summary>
    public static readonly SqlStatement Columns = SqlStatement.Verbatim(JobChangeRowSqlMapper.Columns.All);
}

/// <summary>
/// One change of a job as its client event tells it (spec 0082, FR-028): the job as it stands after the change, and who
/// may be told.
/// </summary>
/// <param name="Id">The job's id.</param>
/// <param name="Name">Its stored name.</param>
/// <param name="Queue">Its queue.</param>
/// <param name="State">Its state as the store writes it (<see cref="JobStates"/>).</param>
/// <param name="Attempt">How often a worker started it.</param>
/// <param name="Progress">Its latest progress report, or <see langword="null"/>.</param>
/// <param name="EndedAt">When it ended, or <see langword="null"/> while it waits or runs.</param>
/// <param name="Tenant">The tenant it is published for, or <see langword="null"/> for none.</param>
/// <param name="NoTenant">Whether it is published for the subscribers in no tenant as well.</param>
internal sealed record JobChange(
    Guid Id,
    string Name,
    string Queue,
    string State,
    int Attempt,
    JobProgressValue? Progress,
    DateTimeOffset? EndedAt,
    string? Tenant,
    bool NoTenant) {
    /// <summary>The change <paramref name="row"/> stands for, of the store <paramref name="storeKey"/>.</summary>
    public static JobChange Of(JobRow row, string storeKey) {
        var (tenant, noTenant) = Audience(storeKey, row.TenantId);
        return new JobChange(row.Id, row.Name, row.Queue, row.State, row.Attempt, ProgressOf(row.ProgressPercent,
            row.ProgressText, row.ProgressOnUtc), row.EndedOnUtc, tenant, noTenant);
    }

    /// <summary>The change <paramref name="row"/> stands for, of the store <paramref name="storeKey"/>.</summary>
    public static JobChange Of(JobChangeRow row, string storeKey) {
        var (tenant, noTenant) = Audience(storeKey, row.TenantId);
        return new JobChange(row.Id, row.Name, row.Queue, row.State, row.Attempt, ProgressOf(row.ProgressPercent,
            row.ProgressText, row.ProgressOnUtc), row.EndedOnUtc, tenant, noTenant);
    }

    /// <summary>
    /// The change of a running <paramref name="job"/> whose attempt ended as <paramref name="state"/> at
    /// <paramref name="now"/>, as <see cref="JobRules.EndAsync"/> wrote it: a job that waits again under <c>Keep</c>,
    /// <c>Replace</c> or <c>Merge</c> takes the current name <paramref name="current"/>; a report the throttle held back
    /// (<paramref name="progress"/>) is the job's progress.
    /// </summary>
    public static JobChange Ended(JobRow job, string state, string storeKey, DateTimeOffset now, string current,
        JobProgressValue? progress) {
        var waits = state == JobStates.Waiting;
        return Of(job, storeKey) with {
            Name = waits && job.SingleWaiting ? current : job.Name,
            State = state,
            EndedAt = waits ? null : now,
            Progress = progress ?? ProgressOf(job.ProgressPercent, job.ProgressText, job.ProgressOnUtc)
        };
    }

    /// <summary>
    /// Who is told of a job (FR-042): those who may read it with <c>jobs.get</c>. Under a store per tenant
    /// (<paramref name="storeKey"/> names it) the store's tenant only, since a caller in no tenant reads the application's
    /// own store there; in a store several tenants share the job's tenant and those in no tenant; a job without a
    /// tenant, or of the application's own store, those in no tenant.
    /// </summary>
    public static (string? Tenant, bool NoTenant) Audience(string storeKey, string? rowTenant) {
        if (storeKey.Length > 0) return (storeKey, false);

        return (string.IsNullOrEmpty(rowTenant) ? null : rowTenant, true);
    }

    /// <summary>The client event of the change.</summary>
    public JobChanged ToEvent() {
        return new JobChanged {
            Id = Id,
            Name = Name,
            Queue = Queue,
            State = JobStates.Parse(State),
            Attempts = Attempt,
            Progress = Progress is { } p
                ? new JobProgress { Percent = p.Percent, Text = p.Text, ReportedAt = p.ReportedAt }
                : null,
            EndedAt = EndedAt
        };
    }

    private static JobProgressValue? ProgressOf(int? percent, string? text, DateTimeOffset? reportedAt) {
        return reportedAt is { } at ? new JobProgressValue(percent, text, at) : null;
    }
}

/// <summary>
/// Publishes the changes of jobs as the client event <c>jobs.changed</c> (spec 0082, FR-028, FR-044, FR-045), on this
/// node, without ever making the caller wait.
/// </summary>
/// <remarks>
/// <para>
/// <b>The caller's side.</b> <see cref="Changed"/> takes a lock for the length of a dictionary write and returns; the
/// first change of a quiet window starts the send on a pool thread, without the caller's execution context. Nothing it
/// does throws to a caller, and a publish that fails is logged at the debug level: a client event is a hint.
/// </para>
/// <para>
/// <b>The window.</b> The send waits <see cref="Window"/> (a quarter of a second, on the application's clock) from the
/// first change, then publishes the last change of each job once per audience. An audience is a tenant, or the
/// subscribers in no tenant. When more than <see cref="MostJobs"/> jobs of one audience changed in the window, that
/// audience gets one event that names no job instead (<see cref="JobChanged.ReadAgain"/>), and the other audiences
/// their events as usual. Changes made while a send publishes wait for the next window.
/// </para>
/// <para>
/// <b>Memory.</b> At most <see cref="MostJobs"/> changes per audience are held, and <see cref="MostHeld"/> in all: an
/// audience that would hold more is told to read again. An audience that overflowed holds nothing but its mark.
/// </para>
/// <para>
/// <b>Off.</b> The feed is off, and <see cref="Changed"/> returns at once, when the host has no
/// <see cref="IClientEventPublisher"/>, or its topics do not include <c>jobs.changed</c> (the Jobs module is switched
/// off). It does not ask <see cref="IClientEventInterest"/>: interest is a node's own, and on PostgreSQL the subscribers of
/// a change may be on another node.
/// </para>
/// </remarks>
internal sealed class JobChangeFeed : IAsyncDisposable, IDisposable {
    /// <summary>How long the feed keeps the last change of each job before it publishes: a quarter of a second.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMilliseconds(250);

    /// <summary>How many jobs of one audience may change in a window before it is told to read again: 50.</summary>
    public const int MostJobs = 50;

    /// <summary>How many changes the feed holds in all, over every audience.</summary>
    public const int MostHeld = 5_000;

    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(5);

    private readonly IClientEventPublisher? _publisher;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private Dictionary<ClientEventScope, Audience> _pending = [];
    private int _held;
    private Task _sending = Task.CompletedTask;
    private Task _window = Task.CompletedTask;
    private bool _sendRunning;
    private bool _disposed;

    /// <param name="services">The host's services, where the client events are looked for.</param>
    /// <param name="time">The application's clock, for the window.</param>
    /// <param name="logger">Where a failed publish is noted.</param>
    public JobChangeFeed(IServiceProvider services, TimeProvider time, ILogger<JobChangeFeed> logger) {
        _time = time;
        _logger = logger;
        // FR-045: both optional. The topic is the Jobs module's; without it a publish would fail at every change.
        if (services.GetService(typeof(IClientEventPublisher)) is IClientEventPublisher publisher
            && services.GetService(typeof(ClientEventTopicManifest)) is ClientEventTopicManifest manifest
            && manifest.Topics.Any(static topic => topic.EventType == typeof(JobChanged)))
            _publisher = publisher;
    }

    /// <summary>Whether the feed publishes: the host has client events and the topic <c>jobs.changed</c>.</summary>
    public bool IsActive => _publisher is not null;

    /// <summary>The send under way, or a completed task: the tests wait for it.</summary>
    internal Task Sending {
        get {
            lock (_gate) return _sending;
        }
    }

    /// <summary>
    /// A change of a job that committed: held for the window, merged with later changes of the job, and published. Never
    /// waits and never throws.
    /// </summary>
    public void Changed(JobChange change) {
        if (_publisher is null) return;

        lock (_gate) {
            if (_disposed) return;

            if (change.Tenant is { } tenant) HoldLocked(ClientEventScope.Tenant(tenant), change);
            if (change.NoTenant || change.Tenant is null) HoldLocked(ClientEventScope.NoTenant, change);
            if (_sendRunning) return;

            _sendRunning = true;
            // The window counts from this change, however late the pool starts the send: its timer starts here.
            _window = Task.Delay(Window, _time, _stop.Token);
            using (ExecutionContext.SuppressFlow()) _sending = Task.Run(SendLoopAsync);
        }
    }

    /// <summary>
    /// Hands <paramref name="change"/> to the feed of <paramref name="services"/> once the transaction of
    /// <paramref name="session"/> committed, or now outside one. A transaction that rolls back, also to a savepoint before
    /// the change, publishes nothing; so does one the store cannot follow.
    /// </summary>
    public static void AfterCommit(ISqlSession session, IServiceProvider services, JobChange change) {
        if (services.GetService(typeof(JobChangeFeed)) is not JobChangeFeed { IsActive: true } feed) return;

        if (session.CurrentTransaction is null) {
            feed.Changed(change);
            return;
        }

        if (services.GetService(typeof(ISqlSessionEnlistment)) is ISqlSessionEnlistment enlistment
            && services.GetService(typeof(JobsCommitted)) is JobsCommitted committed)
            committed.AddChange(enlistment, change);
    }

    /// <summary>Stops the feed: what it holds is dropped, and a send under way is cancelled and waited for.</summary>
    public async ValueTask DisposeAsync() {
        Task sending;
        lock (_gate) {
            if (_disposed) return;

            _disposed = true;
            sending = _sending;
            _pending = [];
            _held = 0;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        // The loop catches what it throws; the wait is for a publish that is on its way.
        await Task.WhenAny(sending, Task.Delay(StopWait, TimeProvider.System, CancellationToken.None))
            .ConfigureAwait(false);
    }

    /// <summary>Stops the feed: what it holds is dropped, and a send under way is cancelled.</summary>
    public void Dispose() {
        lock (_gate) {
            if (_disposed) return;

            _disposed = true;
            _pending = [];
            _held = 0;
        }

        _stop.Cancel();
    }

    private void HoldLocked(ClientEventScope scope, JobChange change) {
        if (!_pending.TryGetValue(scope, out var audience)) {
            audience = new Audience();
            _pending[scope] = audience;
        }

        if (audience.Jobs is not { } jobs) return;

        if (jobs.ContainsKey(change.Id)) {
            jobs[change.Id] = change;
            return;
        }

        if (jobs.Count < MostJobs && _held < MostHeld) {
            jobs[change.Id] = change;
            _held++;
            return;
        }

        // FR-044: more jobs than one window tells one by one; the audience reads again, and holds nothing more.
        _held -= jobs.Count;
        audience.Jobs = null;
    }

    private async Task SendLoopAsync() {
        while (true) {
            Task window;
            lock (_gate) window = _window;
            try {
                await window.ConfigureAwait(false);
            }
            catch (OperationCanceledException) {
                lock (_gate) _sendRunning = false;
                return;
            }

            Dictionary<ClientEventScope, Audience> batch;
            lock (_gate) {
                if (_pending.Count == 0 || _stop.IsCancellationRequested) {
                    _sendRunning = false;
                    return;
                }

                batch = _pending;
                _pending = [];
                _held = 0;
            }

            foreach (var (scope, audience) in batch) {
                if (audience.Jobs is not { } jobs) {
                    await PublishAsync(new JobChanged { ReadAgain = true }, scope, null).ConfigureAwait(false);
                    continue;
                }

                foreach (var change in jobs.Values)
                    await PublishAsync(change.ToEvent(), scope, change.Id).ConfigureAwait(false);
            }

            // The changes made while this send published wait a window of their own; without any the send ends.
            lock (_gate) {
                if (_pending.Count == 0 || _stop.IsCancellationRequested) {
                    _sendRunning = false;
                    return;
                }

                _window = Task.Delay(Window, _time, _stop.Token);
            }
        }
    }

    private async Task PublishAsync(JobChanged @event, ClientEventScope scope, Guid? job) {
        if (_stop.IsCancellationRequested) return;

        try {
            await _publisher!.PublishAsync(@event, scope, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) {
            // Stopping: what was not published is dropped.
        }
        catch (Exception ex) {
            // FR-045: a client event is a hint; the page reads the job again when it reconnects or is refreshed.
            _logger.LogDebug(ex, "The client event of the job {JobId} could not be published.", job);
        }
    }

    // The changes held for one audience in the window, or none once it overflowed and reads again.
    private sealed class Audience {
        public Dictionary<Guid, JobChange>? Jobs { get; set; } = [];
    }
}
