namespace Elarion.Abstractions.Modules;

/// <summary>
/// Declares this assembly the contract of the named module: <c>[assembly: ModuleContracts("TimeTracking")]</c>. Every
/// public type of the assembly is the module's published contract, which other modules may reference and inject.
/// </summary>
/// <remarks>
/// <para>
/// A contract assembly references only <c>Elarion.Abstractions</c>, which bundles no generator; the generators of the
/// assemblies that reference it read this attribute from its metadata. A module whose type injects a type of this
/// assembly depends on the named module, so the bootstrapper initializes the named module first and the host refuses
/// to start when it is disabled or missing.
/// </para>
/// <para>
/// Across assemblies this assembly is the module's only export: a public type in one of the module's implementation
/// assemblies, other than the module class and the handlers the host maps, is reported (<c>ELMOD011</c>). Inside one
/// assembly, <see cref="ModuleContractAttribute"/> marks the contract instead.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // Acme.TimeTracking.Contract
/// [assembly: ModuleContracts("TimeTracking")]
///
/// public interface ITimeTrackingQueries {
///     ValueTask&lt;TimeSummary&gt; SummarizeAsync(Guid workerId, CancellationToken ct = default);
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class ModuleContractsAttribute(string module) : Attribute {
    /// <summary>The name of the module, as its <see cref="AppModuleAttribute"/> declares it.</summary>
    public string Module { get; } = module;
}
