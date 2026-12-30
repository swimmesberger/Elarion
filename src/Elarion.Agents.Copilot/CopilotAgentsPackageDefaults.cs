using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Agents.Copilot;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Agents.Copilot.CopilotAgentsPackageDefaults")]

namespace Elarion.Agents.Copilot;

/// <summary>
/// The default registration of <c>Elarion.Agents.Copilot</c> (ADR-0152, ADR-0207): the agent runtime, with the options
/// <c>UseCopilotAgentRuntime</c> set, unless the host registered another <c>IAgentRuntime</c>.
/// </summary>
public sealed class CopilotAgentsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    /// <remarks>Called by the generated composition of every host that references this package; an application does
    /// not call it.</remarks>
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (!elarion.Uses(ElarionCapability.Agents) && elarion.Options<AgentsOptions>().Independent is null)
            return;

        elarion.Services.AddElarionCopilotAgentRuntime(elarion.Options<CopilotAgentOptions>(),
            elarion.Environment.ContentRootPath);
    }
}
