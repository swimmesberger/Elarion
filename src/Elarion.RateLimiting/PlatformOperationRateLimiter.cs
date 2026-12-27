using System.Collections.Frozen;
using System.Threading.RateLimiting;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;

namespace Elarion.RateLimiting;

/// <summary>Counts with the rate limiters of .NET, one per policy and key; unused ones go away by themselves.</summary>
internal sealed class PlatformOperationRateLimiter : IOperationRateLimiter, IAsyncDisposable, IDisposable {
    private const string Message = "Too many calls.";
    private readonly FrozenDictionary<string, PartitionedRateLimiter<RateLimitedCall>> _policies;

    public PlatformOperationRateLimiter(IEnumerable<RateLimitPolicy> policies, IServiceProvider services) {
        _policies = policies.ToFrozenDictionary(static policy => policy.Name,
            policy => PartitionedRateLimiter.Create<RateLimitedCall, string>(call =>
                // The policy's name is in the key: a limiter that counts outside the process gets it as well, and two
                // policies must not share a count there.
                RateLimitPartition.Get(policy.Name + ":" + policy.Key(call), key => Create(policy, services, key))),
            StringComparer.Ordinal);
    }

    public bool Knows(string policy) {
        return _policies.ContainsKey(policy);
    }

    public async ValueTask<AppError?> CountAsync(RateLimitedCall call, CancellationToken ct) {
        if (!_policies.TryGetValue(call.Policy, out var policy))
            throw new InvalidOperationException(RateLimitingPackageDefaults.Missing(call.Policy, $"Operation '{call.Operation}'"));

        // Only the asynchronous way: a limiter that counts outside the process may refuse every AttemptAcquire.
        using var lease = await policy.AcquireAsync(call, 1, ct).ConfigureAwait(false);
        if (lease.IsAcquired) return null;

        var wait = RetryAfter(lease);
        return AppError.RateLimited(
            wait is { } time ? $"{Message} Try again in {Math.Max(1, Math.Ceiling(time.TotalSeconds)):0} seconds." : Message,
            wait);
    }

    private static RateLimiter Create(RateLimitPolicy policy, IServiceProvider services, string key) {
        var limiter = policy.Limiter(services, key);
        if (limiter is not ConcurrencyLimiter) return limiter;

        limiter.Dispose();
        throw new InvalidOperationException(
            $"The rate limit policy '{policy.Name}' limits how many calls run at the same time, but a call holds nothing "
            + "until its end, so it would let every call in. Use a limiter that counts calls in a time.");
    }

    // The platform's name has a TimeSpan. A limiter from elsewhere may say whole seconds under a name of its own
    // (RATELIMIT_RETRYAFTER of RedisRateLimiting).
    private static TimeSpan? RetryAfter(RateLimitLease lease) {
        if (lease.TryGetMetadata(MetadataName.RetryAfter, out var wait)) return wait;

        foreach (var name in lease.MetadataNames)
            if (name.Replace("_", "", StringComparison.Ordinal).EndsWith("RETRYAFTER", StringComparison.OrdinalIgnoreCase)
                && lease.TryGetMetadata(name, out var value))
                return value switch {
                    TimeSpan time => time,
                    int seconds => TimeSpan.FromSeconds(seconds),
                    long seconds => TimeSpan.FromSeconds(seconds),
                    _ => null
                };

        return null;
    }

    public void Dispose() {
        foreach (var policy in _policies.Values) policy.Dispose();
    }

    public async ValueTask DisposeAsync() {
        foreach (var policy in _policies.Values) await policy.DisposeAsync().ConfigureAwait(false);
    }
}
