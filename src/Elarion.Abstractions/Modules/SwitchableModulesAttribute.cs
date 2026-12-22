namespace Elarion.Abstractions.Modules;

/// <summary>
/// Names the modules the host lets configuration switch off: <c>[assembly: SwitchableModules("Reports", "Exports")]</c>
/// on the host assembly, the one that generates the bootstrapper. A module named here is on unless
/// <c>Modules:{Name}:Enabled</c> is <c>false</c>; every other module is always on.
/// </summary>
/// <remarks>
/// <para>
/// Which modules an application can run without is the host's decision, not the module author's: a packaged module
/// cannot know it. Fewer switchable modules mean fewer disabled states to keep consistent, so a module is not
/// switchable unless the host names it. Only the bootstrapper's own assembly is read; the attribute on a module or
/// part assembly has no effect.
/// </para>
/// <para>
/// The host refuses to start when configuration switches off a module it does not name here, and when an enabled
/// module depends on a disabled one. A disabled module's migration steps still run and its tables stay; only its
/// operations, endpoints, jobs, node timers, event consumers and the rest of its registrations are off. A name no
/// composed module carries is reported (<c>ELMOD014</c>).
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class SwitchableModulesAttribute(params string[] modules) : Attribute {
    /// <summary>The names of the modules configuration may switch off.</summary>
    public IReadOnlyList<string> Modules { get; } = modules;
}
