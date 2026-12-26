namespace Elarion.Connections;

/// <summary>
/// The time one physical send may take, for a connection whose sends run one at a time; compiled into each connection
/// adapter (spec 0110, FR-024). A client that takes no bytes would otherwise hold a sender, and everybody queued behind
/// it, until TCP gives up.
/// </summary>
/// <remarks>
/// A connection has one timer, and a steady stream of sends touches it once per timeout and not once per send: a send
/// that ends only says so, and the timer, when it fires, looks at how long the current send has been going.
/// </remarks>
internal sealed class SendDeadline : IDisposable {
    private readonly Lock _gate = new();
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _timeProvider;
    private readonly Action _onExpired;
    private readonly ITimer? _timer;
    private long _startedAt;
    private bool _sending;
    private bool _scheduled;

    /// <param name="timeout">How long a send may take; <see cref="Timeout.InfiniteTimeSpan"/> for no limit.</param>
    /// <param name="timeProvider">The clock.</param>
    /// <param name="onExpired">Ends the connection; called on a timer's thread, at most once.</param>
    public SendDeadline(TimeSpan timeout, TimeProvider timeProvider, Action onExpired) {
        _timeout = timeout;
        _timeProvider = timeProvider;
        _onExpired = onExpired;
        if (timeout != Timeout.InfiniteTimeSpan)
            _timer = timeProvider.CreateTimer(
                static state => ((SendDeadline)state!).OnTimer(), this, Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
    }

    /// <summary>What a send that ran out of time failed with; <see langword="null"/> while none did.</summary>
    public TimeoutException? Failure { get; private set; }

    /// <summary>A send did not complete at once.</summary>
    public void Start() {
        if (_timer is null) return;

        lock (_gate) {
            _startedAt = _timeProvider.GetTimestamp();
            _sending = true;
            if (_scheduled) return;

            _scheduled = true;
            _timer.Change(_timeout, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>The send ended, however it did.</summary>
    public void Stop() {
        if (_timer is null) return;

        lock (_gate) {
            _sending = false;
        }
    }

    /// <summary>Whether <paramref name="timeout"/> is a time a send can be given.</summary>
    public static void Validate(TimeSpan timeout, string name) {
        if (timeout != Timeout.InfiniteTimeSpan)
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero, name);
    }

    public void Dispose() {
        _timer?.Dispose();
    }

    private void OnTimer() {
        lock (_gate) {
            _scheduled = false;
            if (!_sending) return;

            var left = _timeout - _timeProvider.GetElapsedTime(_startedAt);
            if (left > TimeSpan.Zero) {
                _scheduled = true;
                // Rounded up: a timer counts whole milliseconds and would fire at once for the rest of one.
                _timer!.Change(TimeSpan.FromMilliseconds(Math.Ceiling(left.TotalMilliseconds)),
                    Timeout.InfiniteTimeSpan);
                return;
            }

            _sending = false;
            Failure = new TimeoutException($"The client did not take a send within {_timeout}.");
        }

        _onExpired();
    }
}
