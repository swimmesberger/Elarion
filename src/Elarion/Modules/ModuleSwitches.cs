using Microsoft.Extensions.Configuration;

namespace Elarion.Modules;

/// <summary>
/// The run-time half of the module model that the generated bootstrapper calls: whether a switchable module is on,
/// and the start check that refuses an inconsistent composition. Each module is described by a
/// <see cref="ModuleSwitch"/> the bootstrapper emits from what the generators found at build time.
/// </summary>
/// <remarks>
/// A module is switchable only when the host names it in <c>[assembly: SwitchableModules]</c>; every other module is
/// always on. The dependencies are derived at build time from the types a module injects (ADR-0140).
/// </remarks>
public static class ModuleSwitches {
    /// <summary>
    /// Reads <c>Modules:{module}:Enabled</c> for a switchable module. An absent or blank value means on; a value that
    /// is not a boolean throws, since guessing either way would hide a typo.
    /// </summary>
    /// <remarks>
    /// The value is parsed directly instead of through <c>ConfigurationBinder.GetValue&lt;bool&gt;</c>, whose general
    /// type-converter path is annotated as not trimming-safe; a boolean needs none of it.
    /// </remarks>
    /// <param name="configuration">The host's configuration.</param>
    /// <param name="module">The module name.</param>
    /// <returns>Whether configuration leaves the module on.</returns>
    /// <exception cref="InvalidOperationException">The configured value is not a boolean.</exception>
    public static bool IsEnabled(IConfiguration configuration, string module) {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(module);

        var key = SwitchKey(module);
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
            return true;

        if (bool.TryParse(value, out var parsed))
            return parsed;

        throw new InvalidOperationException($"Configuration value '{key}' must be a boolean.");
    }

    /// <summary>
    /// Refuses to start an inconsistent composition, with one sentence per problem: configuration switches off a
    /// module the host does not name as switchable, or an enabled module depends on a module that is switched off or
    /// not composed.
    /// </summary>
    /// <param name="configuration">The host's configuration.</param>
    /// <param name="modules">Every composed module, as the bootstrapper describes it.</param>
    /// <exception cref="InvalidOperationException">The composition cannot start; the message names every problem.</exception>
    public static void EnsureStartable(IConfiguration configuration, IReadOnlyList<ModuleSwitch> modules) {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(modules);

        var enabled = new Dictionary<string, bool>(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var module in modules) {
            if (module.IsSwitchable) {
                enabled[module.Name] = IsEnabled(configuration, module.Name);
                continue;
            }

            enabled[module.Name] = true;
            if (IsSwitchedOff(configuration, module.Name))
                problems.Add(
                    $"Configuration switches off module '{module.Name}' with '{SwitchKey(module.Name)}', but the host " +
                    "does not name it as switchable; name it in [assembly: SwitchableModules] or remove the setting.");
        }

        foreach (var module in modules) {
            if (!enabled[module.Name])
                continue;

            foreach (var dependency in module.DependsOn) {
                if (!enabled.TryGetValue(dependency, out var dependencyEnabled))
                    problems.Add(
                        $"Module '{module.Name}' depends on module '{dependency}', which the application does not compose.");
                else if (!dependencyEnabled)
                    problems.Add(
                        $"Module '{module.Name}' depends on module '{dependency}', which '{SwitchKey(dependency)}' " +
                        $"switches off; switch '{dependency}' on or '{module.Name}' off.");
            }
        }

        if (problems.Count > 0)
            throw new InvalidOperationException(
                "The modules cannot start as configured:" + Environment.NewLine + string.Join(Environment.NewLine, problems));
    }

    private static bool IsSwitchedOff(IConfiguration configuration, string module) {
        var value = configuration[SwitchKey(module)];
        return !string.IsNullOrWhiteSpace(value) && bool.TryParse(value, out var parsed) && !parsed;
    }

    private static string SwitchKey(string module) {
        return $"Modules:{module}:Enabled";
    }
}

/// <summary>
/// One composed module as the start check sees it: its name, whether the host lets configuration switch it off, and
/// the modules it depends on.
/// </summary>
public sealed record ModuleSwitch {
    /// <summary>The module name.</summary>
    public required string Name { get; init; }

    /// <summary>Whether the host names the module in <c>[assembly: SwitchableModules]</c>.</summary>
    public bool IsSwitchable { get; init; }

    /// <summary>The modules whose types the module's types inject, derived at build time.</summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];
}
