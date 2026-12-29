namespace Elarion.Abstractions.Modules;

/// <summary>
/// Names the opt-in modules the host composes: <c>[assembly: OptInModules("Jobs", "Workflows")]</c> on the host
/// assembly, the one that generates the bootstrapper. A referenced module its author declared with
/// <see cref="AppModuleAttribute.OptIn"/> is in the application only when it is named here; every other referenced module
/// is composed without being named.
/// </summary>
/// <remarks>
/// <para>
/// An opt-in module that is not named contributes nothing: no operation, client event, permission or permission set, and no
/// JSON metadata, and trimming removes its handlers. The package that carries it works without it: jobs run, whether or not
/// anybody can look at them.
/// </para>
/// <para>
/// The name is read at build time, and a mistake is a build error (<c>ELMOD036</c>), since a page that is missing without a
/// word is hard to find. Whether configuration may switch the module off again is <see cref="SwitchableModulesAttribute"/>'s
/// question; a module can be named in both. Only the bootstrapper's own assembly is read.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [assembly: OptInModules("Jobs", "Workflows")]
///
/// builder.AddElarion(elarion => elarion
///     .UsePostgreSql(connectionString)
///     .UseAuthorization(grants => grants.Grant("operator", ElarionPermissionSets.Jobs.Operate)));
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class OptInModulesAttribute(params string[] modules) : Attribute {
    /// <summary>The names of the opt-in modules the application composes.</summary>
    public IReadOnlyList<string> Modules { get; } = modules;
}
