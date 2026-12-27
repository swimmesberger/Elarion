using System.Threading.RateLimiting;
using Elarion.Abstractions.Dispatch;

namespace Elarion.RateLimiting;

/// <summary>One registered policy: what it counts by, and the limiter of one key.</summary>
internal sealed record RateLimitPolicy(
    string Name, Func<RateLimitedCall, string> Key, Func<IServiceProvider, string, RateLimiter> Limiter);
