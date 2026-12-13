namespace Elarion.Abstractions.Modules;

/// <summary>
/// Declares an interface a module requires and does not implement: exactly one implementation, supplied by the host
/// or by another module (ADR-0153). Declare it in the module's contract assembly
/// (<c>[assembly: ModuleContracts]</c>) or in the module's namespace; it is public, because whoever implements it lives
/// outside the module.
/// </summary>
/// <remarks>
/// The host refuses to start while a composed module that is switched on has a required port with no implementation,
/// or with more than one, and says so in one sentence per gap:
/// <c>Module TimeTracking requires IWorkerDirectory, and no implementation is registered.</c> A switched-off module
/// requires nothing. The implementation translates the application's model into the module's; register it like any
/// service, for example as a <c>[Service]</c>.
/// <para>
/// A required port declared in an assembly that belongs to no module, such as <c>IPeopleDirectory</c> in
/// <c>Elarion.Abstractions</c>, is a <b>shared port</b> (ADR-0204): every module that injects it through a constructor
/// parameter requires it, and the host is checked for it once per such module.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [RequiredPort]
/// public interface IWorkerDirectory {
///     ValueTask&lt;Worker?&gt; FindAsync(string person, CancellationToken ct = default);
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Interface, Inherited = false)]
public sealed class RequiredPortAttribute : Attribute;
