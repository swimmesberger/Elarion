using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Agents;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Agents.AgentsPackageDefaults")]

namespace Elarion.Agents;

/// <summary>
/// The default registration of <c>Elarion.Agents</c> (ADR-0152, ADR-0207): the agents' services with the options
/// <c>UseAgents</c> set, the base-directory session store unless another store is registered, and a start check that
/// refuses a host with agents but no agent runtime or no model endpoint.
/// </summary>
public sealed class AgentsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    /// <remarks>Called by the generated composition of every host that references this package; an application does
    /// not call it.</remarks>
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (!elarion.Uses(ElarionCapability.Agents))
            return;

        var options = elarion.Options<AgentsOptions>();
        elarion.Services.AddElarionAgents(options, elarion.Environment.ContentRootPath);
        // What an agent lacks matters only where the module runs.
        elarion.CheckAtStart(static services =>
            services.GetServices<ElarionCapabilityUse>().Any(static use => use is { Capability: ElarionCapability.Agents, IsRequired: true })
                ? AgentsStartCheck.Check(services)
                : null);
    }
}
