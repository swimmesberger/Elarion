using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Hosting;

/// <summary>The uses of capabilities a composition holds (ADR-0306), as the generated registration and the host recorded them.</summary>
internal static class ElarionCapabilityUses {
    /// <summary>
    /// Every use, in registration order. A module compiled before a declared setting was recorded as a use (spec 0155,
    /// FR-007) registers its definitions only, so they stand for the use.
    /// </summary>
    public static List<ElarionCapabilityUse> Of(IServiceCollection services) {
        var uses = new List<ElarionCapabilityUse>();
        var settings = new List<ModuleSettingDefinitions>();
        foreach (var descriptor in services) {
            if (descriptor.IsKeyedService)
                continue;

            if (descriptor.ImplementationInstance is ElarionCapabilityUse use)
                uses.Add(use);
            else if (descriptor.ImplementationInstance is ModuleSettingDefinitions { Definitions.Count: > 0 } definitions)
                settings.Add(definitions);
        }

        foreach (var module in settings.Select(static definitions => definitions.Module).Distinct(StringComparer.Ordinal))
            if (!uses.Any(use => use is { Capability: ElarionCapability.Settings, Contract: null } && use.Module == module))
                uses.Add(new ElarionCapabilityUse {
                    Capability = ElarionCapability.Settings, Module = module, Handler = "[SettingDefinitions]"
                });

        return uses;
    }
}
