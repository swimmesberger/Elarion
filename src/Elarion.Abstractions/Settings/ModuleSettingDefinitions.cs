namespace Elarion.Abstractions.Settings;

/// <summary>
/// The setting definitions a composed module declares (spec 0057): the composition registers one per module that is
/// switched on and declares settings, from its <c>[SettingDefinitions]</c> containers, <c>internal</c> ones included,
/// so the host's settings catalog takes them without the host naming them. A test or a tool can list them with
/// <c>GetServices&lt;ModuleSettingDefinitions&gt;()</c>.
/// </summary>
/// <param name="Module">The module that declares the settings.</param>
/// <param name="Definitions">Its definitions, in declaration order of its containers.</param>
public sealed record ModuleSettingDefinitions(string Module, IReadOnlyList<SettingDefinition> Definitions);
