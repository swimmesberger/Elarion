namespace Elarion.Tests.Migrations;

/// <summary>
/// The clock of a migration run in a test (spec 0106): a pause ends as soon as <paramref name="during"/>, called with the
/// pause's number from 1, is done. The test acts in the pause, when no run holds a lock, and nothing waits by time.
/// </summary>
internal sealed class PauseClock(Func<int, Task>? during = null) : TimeProvider {
    private readonly List<TimeSpan> _pauses = [];

    /// <summary>The pauses so far, in order.</summary>
    public IReadOnlyList<TimeSpan> Pauses => _pauses;

    /// <summary>What <c>during</c> threw, for the test to report instead of the migration's outcome.</summary>
    public Exception? Failure { get; private set; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
        _pauses.Add(dueTime);
        var timer = new Timer();
        _ = RunAsync(_pauses.Count);
        return timer;

        async Task RunAsync(int number) {
            // Off the caller's stack: Task.Delay is still creating its timer.
            await Task.Yield();
            try {
                if (during is not null) await during(number);
            }
            catch (Exception ex) {
                Failure ??= ex;
            }

            if (!timer.IsDisposed) callback(state);
        }
    }

    private sealed class Timer : ITimer {
        private volatile bool _disposed;

        public bool IsDisposed => _disposed;

        public bool Change(TimeSpan dueTime, TimeSpan period) {
            return !_disposed;
        }

        public void Dispose() {
            _disposed = true;
        }

        public ValueTask DisposeAsync() {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
