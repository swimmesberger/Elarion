using System.Diagnostics;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Scheduling;
using Elarion.Abstractions.Substitution;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Elarion.Scheduling;

/// <summary>
/// Runs the node timers of the composed modules (spec 0069, FR-025 to FR-030): one loop per timer, on this node only.
/// A loop runs the method in a scope of its own as an application call, then waits on <see cref="TimeProvider"/> for the
/// interval, counted from the end of the run. No queue, no limit and no store: a host without a database runs timers.
/// </summary>
/// <remarks>
/// <para>
/// The values are resolved through <see cref="IVariableSource"/> before every wait. The host refuses to start with a
/// value that cannot be used; a value that turns unusable while the host runs is logged, and the timer keeps the last
/// values that could be used. A change that the source reports ends the wait at once, so a shorter interval, a switched-on
/// timer or a shorter initial delay applies without a restart.
/// </para>
/// <para>
/// At shutdown the loops end with the host: a run in progress gets its token cancelled, and the host awaits it within its
/// shutdown timeout, as it awaits every <see cref="BackgroundService"/>.
/// </para>
/// </remarks>
internal sealed class NodeTimerService(
    IEnumerable<NodeTimerDescriptor> descriptors,
    IServiceScopeFactory scopeFactory,
    IVariableSource variables,
    TimeProvider timeProvider,
    ILogger<NodeTimerService> logger) : BackgroundService {
    // The longest single wait, so a long interval stays within the timer's range; the loop waits again after it.
    private static readonly TimeSpan MaxWaitSlice = TimeSpan.FromDays(1);

    private readonly TimerLoop[] _timers = descriptors.Select(static descriptor => new TimerLoop(descriptor)).ToArray();

    // Completed and replaced when the variable source reports a change, so every loop's wait ends and re-resolves.
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IDisposable? _subscription;

    /// <summary>
    /// Resolves every timer's values before the loops start, so a configured value that cannot be used fails the host's
    /// start with a message that names the timer instead of a loop that never runs.
    /// </summary>
    public override Task StartAsync(CancellationToken cancellationToken) {
        var problems = new List<string>();
        foreach (var timer in _timers)
            if (TryResolve(timer.Descriptor, variables, out var settings, out var problem))
                timer.Settings = settings;
            else
                problems.Add($"'{timer.Descriptor.Name}': {problem}");

        if (problems.Count > 0)
            throw new InvalidOperationException(
                $"The node timer(s) cannot run with their configured values: {string.Join("; ", problems)}.");

        if (variables is IObservableVariableSource observable)
            _subscription = ChangeToken.OnChange(observable.Watch, SignalChange);

        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        try {
            // Each loop on the thread pool, so a method that blocks before its first await holds up no other timer.
            await Task.WhenAll(_timers.Select(timer => Task.Run(() => LoopAsync(timer, stoppingToken), CancellationToken.None)));
        }
        finally {
            _subscription?.Dispose();
        }
    }

    /// <inheritdoc />
    public override void Dispose() {
        _subscription?.Dispose();
        base.Dispose();
    }

    private void SignalChange() {
        Interlocked.Exchange(ref _changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .TrySetResult();
    }

    private async Task LoopAsync(TimerLoop timer, CancellationToken stoppingToken) {
        // The time the wait counts from: the start, until the first run; then the end of the run before.
        var anchor = timeProvider.GetUtcNow();
        var hasRun = false;
        try {
            while (!stoppingToken.IsCancellationRequested) {
                // Taken before the values are read, so a change between the two still ends the wait below.
                var changed = Volatile.Read(ref _changed).Task;
                var settings = Current(timer);
                var due = anchor + (hasRun ? settings.Interval : settings.InitialDelay);
                var remaining = due - timeProvider.GetUtcNow();
                if (remaining > TimeSpan.Zero) {
                    await WaitAsync(changed, remaining, stoppingToken);
                    continue;
                }

                if (!settings.Enabled) {
                    // Switched off: look again after an interval, or as soon as a value changes. The anchor stays, so a
                    // timer switched on again runs at once when its interval has passed since its last run.
                    await WaitAsync(changed, settings.Interval, stoppingToken);
                    continue;
                }

                await RunAsync(timer.Descriptor, stoppingToken);
                anchor = timeProvider.GetUtcNow();
                hasRun = true;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // The host stops.
        }
    }

    private async Task WaitAsync(Task changed, TimeSpan delay, CancellationToken stoppingToken) {
        if (delay > MaxWaitSlice) delay = MaxWaitSlice;

        try {
            await changed.WaitAsync(delay, timeProvider, stoppingToken);
        }
        catch (TimeoutException) {
            // The time has come.
        }
    }

    private async Task RunAsync(NodeTimerDescriptor descriptor, CancellationToken stoppingToken) {
        using var activity = NodeTimerTelemetry.StartRun(descriptor.Name);
        var started = timeProvider.GetTimestamp();
        var outcome = "succeeded";
        try {
            // A timer runs on behalf of the application (ADR-0141), in a scope of its own, as its module's code
            // (ADR-0181), so the statements it sends take on its module's database role.
            using var call = ApplicationCall.Begin();
            await using var scope = scopeFactory.CreateAsyncScope();
            using var code = ModuleCode.EnterIfTracked(scope.ServiceProvider, descriptor.DeclaringType);
            // A routine run is not news: a timer on a short interval must not flood the log.
            logger.LogDebug("Running node timer {NodeTimer}.", descriptor.Name);
            await descriptor.InvokeAsync(scope.ServiceProvider, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            outcome = "cancelled";
            activity?.SetStatus(ActivityStatusCode.Error, "cancelled");
            throw;
        }
        catch (Exception ex) {
            // A failed run is logged and counted; the timer goes on with its next run (FR-027).
            outcome = "failed";
            logger.LogError(ex, "Node timer {NodeTimer} failed; it runs again after its interval.", descriptor.Name);
            NodeTimerTelemetry.RecordFailure(descriptor.Name);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection {
                { "exception.type", ex.GetType().FullName },
                { "exception.message", ex.Message }
            }));
        }
        finally {
            activity?.SetTag(NodeTimerTelemetry.OutcomeTag, outcome);
            if (outcome == "succeeded")
                logger.LogDebug("Node timer {NodeTimer} ran in {ElapsedMilliseconds} ms.", descriptor.Name,
                    (long)timeProvider.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    // The timer's values now, or the last that could be used when a changed value cannot; said once per new problem.
    private NodeTimerSettings Current(TimerLoop timer) {
        if (TryResolve(timer.Descriptor, variables, out var settings, out var problem)) {
            timer.Settings = settings;
            timer.Problem = null;
            return settings;
        }

        if (!string.Equals(timer.Problem, problem, StringComparison.Ordinal)) {
            timer.Problem = problem;
            logger.LogError("Node timer {NodeTimer} keeps its last values: {Problem}", timer.Descriptor.Name, problem);
        }

        return timer.Settings;
    }

    /// <summary>
    /// Resolves a timer's placeholders and reads its values, or says why they cannot be used: an interval that is not
    /// positive, an initial delay below zero, a switch that is neither true nor false, a placeholder without a value.
    /// </summary>
    internal static bool TryResolve(
        NodeTimerDescriptor descriptor,
        IVariableSource variables,
        out NodeTimerSettings settings,
        out string? problem) {
        settings = default;
        try {
            var intervalText = Value(descriptor.Interval, variables, "Interval");
            if (Duration(intervalText, "Interval", out problem) is not { } interval) return false;

            if (interval <= TimeSpan.Zero) {
                problem = $"Interval '{intervalText}' must be greater than zero";
                return false;
            }

            var initialDelay = TimeSpan.Zero;
            if (descriptor.InitialDelay is not null) {
                var text = Value(descriptor.InitialDelay, variables, "InitialDelay");
                if (Duration(text, "InitialDelay", out problem) is not { } delay) return false;

                if (delay < TimeSpan.Zero) {
                    problem = $"InitialDelay '{text}' must not be negative";
                    return false;
                }

                initialDelay = delay;
            }

            var enabled = true;
            if (descriptor.Enabled is not null) {
                // A placeholder that is not configured and has no default means enabled.
                var text = VariableSubstitution.Resolve(descriptor.Enabled, variables);
                if (!string.IsNullOrWhiteSpace(text) && !bool.TryParse(text.Trim(), out enabled)) {
                    problem = $"Enabled '{text}' is neither true nor false";
                    return false;
                }
            }

            settings = new NodeTimerSettings(interval, initialDelay, enabled);
            problem = null;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException) {
            problem = ex.Message;
            return false;
        }
    }

    private static string Value(string declared, IVariableSource variables, string name) {
        var value = VariableSubstitution.Resolve(declared, variables);
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException(
                $"{name} '{declared}' has no value: the key is not configured and the placeholder has no ':-' default");

        return value.Trim();
    }

    private static TimeSpan? Duration(string text, string name, out string? problem) {
        try {
            problem = null;
            return Durations.Parse(text);
        }
        catch (FormatException) {
            problem = IsCron(text)
                ? $"{name} '{text}' is a cron expression, and a node timer repeats after an interval; work at set times "
                  + "is a job with [Schedule]"
                : $"{name} '{text}' cannot be read; use a time span (\"00:05:00\") or a number with ms, s, m, h or d (\"5m\")";
            return null;
        }
        catch (OverflowException) {
            problem = $"{name} '{text}' is too long";
            return null;
        }
    }

    private static bool IsCron(string text) {
        try {
            CronExpression.Parse(text);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException) {
            return false;
        }
    }

    // A timer and what its loop last read; written by its own loop and by the start only.
    private sealed class TimerLoop(NodeTimerDescriptor descriptor) {
        public NodeTimerDescriptor Descriptor { get; } = descriptor;

        public NodeTimerSettings Settings { get; set; }

        public string? Problem { get; set; }
    }
}

/// <summary>A node timer's values, resolved and read.</summary>
internal readonly record struct NodeTimerSettings(TimeSpan Interval, TimeSpan InitialDelay, bool Enabled);

/// <summary>Registers the node timer service; the composition calls it when a composed module has a timer.</summary>
internal static class NodeTimerRegistration {
    /// <summary>
    /// Adds the hosted service that runs every registered <see cref="NodeTimerDescriptor"/>, and the configuration-backed
    /// <see cref="IVariableSource"/> when none is registered. Calling it again adds nothing.
    /// </summary>
    public static IServiceCollection AddElarionNodeTimers(this IServiceCollection services) {
        services.AddElarionVariableSubstitution();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, NodeTimerService>());
        return services;
    }
}
