namespace Elarion.Abstractions.Modules;

/// <summary>
/// Declares an interface other modules contribute to: any number of implementations, which the declaring module
/// consumes as a set by injecting <c>IEnumerable&lt;T&gt;</c> (ADR-0153). Declare it in the module's contract assembly
/// (<c>[assembly: ModuleContracts]</c>) or in the module's namespace; it is public, because the contributors live
/// outside the module.
/// </summary>
/// <remarks>
/// No contribution is a designed state, not a gap: the host starts, and the module shows its empty state. The owner
/// fixes the payload, the order and what many contributions mean; a contributor adds its implementation like any
/// service, for example as a <c>[Service]</c>, and depends on the owner, never the reverse.
/// </remarks>
/// <example>
/// <code>
/// [ExtensionPoint]
/// public interface ITimeEntryRule {
///     ValueTask&lt;string?&gt; CheckAsync(RecordTimeCommand entry, CancellationToken ct = default);
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Interface, Inherited = false)]
public sealed class ExtensionPointAttribute : Attribute;
