using Microsoft.Extensions.Logging;

namespace Elarion.Jobs;

/// <summary>
/// The throttle of one run's progress reports (spec 0082, FR-022): at most one write per interval, however often the
/// handler reports, and the latest report not lost.
/// </summary>
/// <remarks>
/// <para>
/// The interval counts from the last write that was tried, not the last that went through: a write the store could not
/// make (the run's own transaction holds the row, see <see cref="JobRunStore"/>) is tried again an interval later, never at
/// every report. A report inside the interval is kept as the latest and written by a timer when the interval has passed,
/// so a report followed by a long silent step is seen; the timer runs on the application's clock, which a test moves.
/// </para>
/// <para>
/// At most one write is under way at a time: a report while one is does not start another, and the write that ends
/// schedules the next when a newer report came meanwhile. The handler never waits for a write it did not start.
/// <see cref="Close"/> ends the run's reporting and answers the latest report that was not written, which the end of the
/// attempt writes in its own statement. A write that is still under way then may land before that end, which overwrites
/// it, or after it, when its fence (the attempt of a running job) matches no row.
/// </para>
/// </remarks>
internal sealed class JobProgressReporter : IDisposable {
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private readonly TimeSpan _interval;
    private readonly Func<JobProgressValue, CancellationToken, Task<bool>> _write;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _closing = new();
    private JobProgressValue? _latest;
    private long _reported;
    private long _written;
    private DateTimeOffset? _lastTry;
    private ITimer? _timer;
    private bool _writing;
    private bool _closed;
    private int _writes;

    /// <summary>Creates the throttle of one run.</summary>
    /// <param name="time">The application's clock, for the times of the reports and the interval.</param>
    /// <param name="interval">The least time between two writes.</param>
    /// <param name="write">Writes a report: <see langword="true"/> when it went through, <see langword="false"/> when the
    /// store could not write it now.</param>
    /// <param name="logger">Where a failed write is noted.</param>
    public JobProgressReporter(TimeProvider time, TimeSpan interval,
        Func<JobProgressValue, CancellationToken, Task<bool>> write, ILogger logger) {
        _time = time;
        _interval = interval;
        _write = write;
        _logger = logger;
    }

    /// <summary>How many writes were tried, for tests.</summary>
    internal int Writes => Volatile.Read(ref _writes);

    /// <summary>The latest report, written or not, or <see langword="null"/> before the first.</summary>
    public JobProgressValue? Latest {
        get {
            lock (_gate) return _latest;
        }
    }

    /// <summary>The latest report that was not written, or <see langword="null"/>.</summary>
    public JobProgressValue? Unwritten {
        get {
            lock (_gate) return _reported > _written ? _latest : null;
        }
    }

    /// <summary>Records a report and writes it when the interval allows; the arguments are checked.</summary>
    public async ValueTask ReportAsync(int? percent, string? text, CancellationToken ct) {
        JobProgressValue value;
        long number;
        lock (_gate) {
            if (_closed) return;

            var now = _time.GetUtcNow();
            // As exact as PostgreSQL stores it, so the event of the report and what is read back later carry the same time.
            _latest = new JobProgressValue(percent, text, now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond)));
            number = ++_reported;
            if (_writing || (_lastTry is { } last && now - last < _interval)) {
                ScheduleLocked(now);
                return;
            }

            _writing = true;
            _lastTry = now;
            value = _latest;
        }

        await WriteAsync(value, number, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the run's reporting: no further write starts, the timer stops, and a write under way is cancelled.
    /// </summary>
    /// <returns>The latest report that was not written, for the end of the attempt; <see langword="null"/> when none.</returns>
    public JobProgressValue? Close() {
        lock (_gate) {
            if (!_closed) {
                _closed = true;
                _timer?.Dispose();
                _timer = null;
                _closing.Cancel();
            }

            return _reported > _written ? _latest : null;
        }
    }

    /// <inheritdoc />
    public void Dispose() {
        // The source is not disposed: a write of the timer may still read its token, and it holds no timer of its own.
        Close();
    }

    private async Task WriteAsync(JobProgressValue value, long number, CancellationToken ct) {
        Interlocked.Increment(ref _writes);
        var written = false;
        try {
            written = await _write(value, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // The handler's token goes on to the handler; the run's end only stops a write of the timer. The report stays
            // unwritten either way.
            if (ct != _closing.Token) throw;
        }
        catch (Exception ex) {
            // Progress is no reason for the attempt to fail: the report is tried again an interval later, or written
            // with the end of the attempt.
            _logger.LogDebug(ex, "A progress report of a job could not be written; it is tried again.");
        }
        finally {
            lock (_gate) {
                _writing = false;
                if (written && number > _written) _written = number;
                if (!_closed && _reported > _written) ScheduleLocked(_time.GetUtcNow());
            }
        }
    }

    // The timer's write of the latest report, once the interval since the last try has passed.
    private void ScheduleLocked(DateTimeOffset now) {
        var due = _lastTry is { } last ? last + _interval - now : TimeSpan.Zero;
        if (due < TimeSpan.Zero) due = TimeSpan.Zero;
        if (_timer is not null) {
            _timer.Change(due, Timeout.InfiniteTimeSpan);
            return;
        }

        // The timer carries no ambient state of the handler's (its tenant, its activity) into the write.
        using (ExecutionContext.SuppressFlow())
            _timer = _time.CreateTimer(static state => ((JobProgressReporter)state!).OnTimer(), this, due,
                Timeout.InfiniteTimeSpan);
    }

    private void OnTimer() {
        JobProgressValue value;
        long number;
        lock (_gate) {
            if (_closed || _writing || _reported <= _written) return;

            var now = _time.GetUtcNow();
            if (_lastTry is { } last && now - last < _interval) {
                ScheduleLocked(now);
                return;
            }

            _writing = true;
            _lastTry = now;
            value = _latest!;
            number = _reported;
        }

        // Observed: WriteAsync handles every failure itself, and the run's end cancels it.
        _ = WriteAsync(value, number, _closing.Token);
    }
}
