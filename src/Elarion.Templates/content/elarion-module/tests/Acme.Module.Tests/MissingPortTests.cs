using Xunit;

namespace Acme.Module.Tests;

/// <summary>
/// The missing-port test: the reference host with a required port taken away does not start, with one sentence that
/// names the module and the port. It needs no database: the check runs while the host builds its services.
/// </summary>
public sealed class MissingPortTests {
    [Fact]
    public void WithoutAnOwnerDirectory_TheHostDoesNotStart_NamingTheModuleAndThePort() {
        var builder = ReferenceHost.Compose("Host=unused", withoutPorts: true);

        var refused = Assert.Throws<InvalidOperationException>(() => builder.Build());

        Assert.Contains("Module TemplateModule requires IOwnerDirectory, and no implementation is registered.", refused.Message);
    }
}
