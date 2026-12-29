using Billing.Application.Modules.Invoicing.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Billing.Tests;

/// <summary>
/// The Billing host on a clock the test moves (<see cref="Clock"/>), for work that waits for days: a test moves it with
/// <c>Jobs.AdvanceAsync</c>, which runs what came due. The collections agency is a recorder, and the mails are kept
/// (<c>Mail.ListAsync</c>), so a test sees what went out.
/// </summary>
public sealed class BillingHostOnATestClock : BillingHost {
    /// <summary>The host's clock: now, at a whole microsecond, as PostgreSQL stores it.</summary>
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(
        DateTimeOffset.UtcNow.Ticks / TimeSpan.TicksPerMicrosecond * TimeSpan.TicksPerMicrosecond, TimeSpan.Zero));

    /// <summary>What the host told the collections agency.</summary>
    public RecordingCollectionsAgency Agency { get; } = new();

    protected override void ConfigureServices(IServiceCollection services) {
        services.AddSingleton<TimeProvider>(Clock);
        services.AddScoped<ICollectionsAgency>(_ => Agency);
    }
}
