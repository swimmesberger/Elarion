using System.Globalization;
using System.Runtime.ExceptionServices;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Hosting;

/// <summary>What <c>elarion.WaitForDatabase(limit)</c> chose.</summary>
internal sealed class DatabaseStartWaitOptions {
    /// <summary>How long the start waits for the database; zero does not wait.</summary>
    public TimeSpan Limit { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// Holds the start until the host's database answers (ADR-0272), as after a reboot that brings the application up first. The
/// second hosted service, after the start check, so migrations and everything else that needs the database come later. A
/// database that answers and refuses ends the start, because waiting would not help.
/// </summary>
internal sealed partial class DatabaseStartWait(
    IDatabaseProbe? probe,
    TimeSpan limit,
    TimeProvider time,
    ILogger<DatabaseStartWait> logger) : IHostedService {
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    // Longer than the health's: a database that has just come up may take a while for its first connection.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LeastPatience = TimeSpan.FromMilliseconds(100);

    public async Task StartAsync(CancellationToken cancellationToken) {
        // An export of the application's contracts builds and starts the host on a machine without a database.
        if (probe is null || BuildTimeExport.IsRunning) return;

        var started = time.GetTimestamp();
        string? reported = null;
        while (true) {
            // Never none or less: a timer may overshoot the limit, and the question needs a moment to be one.
            var left = limit - time.GetElapsedTime(started);
            var patience = left > Patience ? Patience : left < LeastPatience ? LeastPatience : left;
            var result = await probe.ProbeBeforeMigrationsAsync(patience, cancellationToken).ConfigureAwait(false);
            if (result.HasAnswered) {
                if (reported is not null) LogAnswered(time.GetElapsedTime(started).TotalSeconds);
                return;
            }

            if (!result.MayPass) {
                if (result.Exception is { } refusal) ExceptionDispatchInfo.Throw(refusal);
                throw new InvalidOperationException($"The database refuses the application: {result.Reason}");
            }

            if (time.GetElapsedTime(started) + Pause >= limit)
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                    $"The database did not answer within {limit.TotalSeconds:0.#} seconds: {result.Reason}"), result.Exception);

            if (result.Reason != reported) LogWaiting(result.Reason);
            reported = result.Reason;
            await Task.Delay(Pause, time, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }

    [LoggerMessage(LogLevel.Warning, "Waiting for the database: {Reason}")]
    private partial void LogWaiting(string? reason);

    [LoggerMessage(LogLevel.Information, "The database answers after {Seconds:0.0} seconds")]
    private partial void LogAnswered(double seconds);
}
