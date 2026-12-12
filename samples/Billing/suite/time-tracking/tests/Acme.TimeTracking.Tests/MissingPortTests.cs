using Xunit;

namespace Acme.TimeTracking.Tests;

/// <summary>
/// The missing-port test: the reference host without the application's booking targets does not start, with one
/// sentence that names the module and the port. It needs no database: the check runs while the host builds its services.
/// </summary>
public sealed class MissingPortTests {
    [Fact]
    public void WithoutBookingTargets_TheHostDoesNotStart_NamingTheModuleAndThePort() {
        var builder = ReferenceHost.Compose("Host=unused", withoutPorts: true);

        var refused = Assert.Throws<InvalidOperationException>(() => builder.Build());

        Assert.Contains("Module TimeTracking requires IBookingTargets, and no implementation is registered.", refused.Message);
    }
}
