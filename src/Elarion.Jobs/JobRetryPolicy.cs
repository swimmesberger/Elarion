using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Resilience;

namespace Elarion.Jobs;

/// <summary>
/// The attempts and delays a job's failures are retried with (spec 0068, FR-029): ten attempts, ten seconds doubling to an
/// hour with jitter, or the named <c>[ResiliencePolicy]</c>'s attempts, delays and timeout.
/// </summary>
internal sealed record JobRetryPolicy {
    public static readonly JobRetryPolicy Default = new() {
        Attempts = 10,
        Delay = TimeSpan.FromSeconds(10),
        Backoff = ResilienceBackoffType.Exponential,
        MaxDelay = TimeSpan.FromHours(1),
        UseJitter = true
    };

    /// <summary>The attempts in all, the first included.</summary>
    public required int Attempts { get; init; }

    public required TimeSpan Delay { get; init; }

    public required ResilienceBackoffType Backoff { get; init; }

    public TimeSpan? MaxDelay { get; init; }

    public bool UseJitter { get; init; }

    /// <summary>How long one attempt may run before its token is cancelled; <see langword="null"/> for no limit.</summary>
    public TimeSpan? Timeout { get; init; }

    public static JobRetryPolicy Of(ResiliencePolicyMetadata policy) {
        ArgumentNullException.ThrowIfNull(policy);
        return policy.Retry is { } retry
            ? new JobRetryPolicy {
                Attempts = Math.Max(1, retry.MaxRetryAttempts + 1),
                Delay = retry.Delay,
                Backoff = retry.Backoff,
                MaxDelay = retry.MaxDelay,
                UseJitter = retry.UseJitter,
                Timeout = policy.Timeout
            }
            : Default with { Attempts = 1, Timeout = policy.Timeout };
    }

    /// <summary>The delay after the <paramref name="failures"/>-th failure, starting at 1.</summary>
    public TimeSpan DelayAfter(int failures, Func<double> random) {
        var factor = Backoff switch {
            ResilienceBackoffType.Constant => 1d,
            ResilienceBackoffType.Linear => failures,
            _ => Math.Pow(2d, Math.Clamp(failures - 1, 0, 30))
        };
        var ticks = Math.Min(Delay.Ticks * factor, TimeSpan.MaxValue.Ticks / 2d);
        if (MaxDelay is { } max) ticks = Math.Min(ticks, max.Ticks);
        // Jitter of ±25 % spreads jobs that failed together, as after an outage, so they are not due at one instant.
        if (UseJitter && ticks > 0) ticks *= 0.75 + random() * 0.5;
        if (MaxDelay is { } cap) ticks = Math.Min(ticks, cap.Ticks);
        return TimeSpan.FromTicks((long)ticks);
    }
}

/// <summary>The retry policy of each composed job.</summary>
internal sealed class JobRetryPolicies {
    private readonly Dictionary<string, JobRetryPolicy> _byJob = new(StringComparer.Ordinal);
    private readonly List<string> _gaps = [];

    public JobRetryPolicies(JobCatalog catalog, IEnumerable<ResiliencePolicyMetadataRegistration> policies) {
        var byName = policies.GroupBy(static p => p.Metadata.Name, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.Last().Metadata, StringComparer.Ordinal);
        foreach (var job in catalog.All) {
            if (job.RetryPolicy is not { } name) continue;

            if (byName.TryGetValue(name, out var metadata))
                _byJob[job.Name] = JobRetryPolicy.Of(metadata);
            else
                _gaps.Add($"The job '{job.Name}' ({job.HandlerType.Name} of module {job.Module}) retries by the "
                          + $"resilience policy '{name}', which no composed module declares with [ResiliencePolicy].");
        }
    }

    public JobRetryPolicy Of(JobDescriptor job) {
        return _byJob.GetValueOrDefault(job.Name) ?? JobRetryPolicy.Default;
    }

    /// <summary>Refuses to go on when a job names a policy nobody declares.</summary>
    /// <param name="what">What cannot go on, which starts the message.</param>
    public void Validate(string what) {
        if (_gaps.Count > 0)
            throw new InvalidOperationException(what + string.Concat(_gaps.Select(static g => Environment.NewLine + "- " + g)));
    }
}
