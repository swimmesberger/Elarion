using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Elarion.AspNetCore;

/// <summary>The database's part of the host's health (ADR-0272).</summary>
internal sealed class DatabaseHealthCheck(IDatabaseProbe probe) : IHealthCheck {
    public const string Name = "elarion.database";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default) {
        var result = await probe.ProbeAsync(Patience, cancellationToken).ConfigureAwait(false);
        // Without the exception: whoever asks does so every few seconds, and the log needs the reason, not a stack trace.
        return result.HasAnswered ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy(result.Reason);
    }
}
