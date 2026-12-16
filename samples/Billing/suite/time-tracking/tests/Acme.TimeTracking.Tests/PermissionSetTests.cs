using Elarion.Abstractions.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acme.TimeTracking.Tests;

/// <summary>
/// The module's permission sets (ADR-0217): a host grants "Book time" and "Plan tasks" to its roles and never needs to
/// know the module's operations, so every permission of the module is in a set. It needs no database: the host is
/// composed, not started.
/// </summary>
public sealed class PermissionSetTests {
    [Fact]
    public void EveryPermissionOfTheModule_IsInOneOfItsSets() {
        using var host = ReferenceHost.Compose("Host=unused").Build();
        var module = host.Services.GetRequiredService<IPermissionCatalog>().Modules
            .Single(static module => module.Module == "TimeTracking");

        Assert.Equal(["timeTracking:bookTime", "timeTracking:planTasks"], module.PermissionSets.Select(static set => set.Id));
        var inASet = module.PermissionSets.SelectMany(static set => set.Permissions).ToHashSet(StringComparer.Ordinal);
        Assert.All(module.Permissions, entry => Assert.Contains(entry.Permission, inASet));
    }
}
