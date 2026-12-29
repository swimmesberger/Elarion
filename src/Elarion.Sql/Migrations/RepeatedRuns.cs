using System.ComponentModel;
using Microsoft.Extensions.Logging;

namespace Elarion.Migrations;

/// <summary>
/// How often and when work of a migration run that did not get a lock runs again (ADR-0264): ten runs, with pauses in
/// which the work holds no lock, so the queries that queued behind it run. Not configurable on purpose; the pauses add up
/// to about two and a half minutes, which outlasts an ordinary report and still ends a start that cannot succeed.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class RepeatedRuns {
    /// <summary>The runs in all, the first one included.</summary>
    public const int Max = 10;

    /// <summary>The pause after the run with the number <paramref name="run"/>: 1, 2, 4, 8 and 16 seconds, then 30 each.</summary>
    public static TimeSpan PauseAfter(int run) {
        return TimeSpan.FromSeconds(run <= 5 ? 1 << (run - 1) : 30);
    }

    /// <summary>Says that <paramref name="subject"/> runs again, and waits until it may.</summary>
    /// <param name="subject">What runs again, as the message names it: <c>Migration V1__a.sql of the application's stream</c>.</param>
    /// <param name="conflict">Why the run ended.</param>
    /// <param name="run">The number of the run that ended, from 1.</param>
    /// <param name="time">The clock the pause goes by.</param>
    /// <param name="logger">Takes the warning.</param>
    /// <param name="cancellationToken">Ends the pause at once.</param>
    public static Task PauseAsync(string subject, MigrationLockConflict conflict, int run, TimeProvider time,
        ILogger logger, CancellationToken cancellationToken) {
        var pause = PauseAfter(run);
        logger.LogWarning("{Subject} {Reason} (run {Run} of {MaxRuns}); it runs again in {PauseSeconds} s.",
            subject, Reason(conflict), run, Max, (int)pause.TotalSeconds);
        return Task.Delay(pause, time, cancellationToken);
    }

    /// <summary>Why a run ended, to follow the subject of a sentence.</summary>
    public static string Reason(MigrationLockConflict conflict) {
        return conflict.IsDeadlock
            ? "was ended by a deadlock with another session"
            : "waited too long for a lock that another session holds";
    }
}
