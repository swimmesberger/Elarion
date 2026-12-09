namespace Elarion.Abstractions.Serialization;

/// <summary>
/// Asks Elarion's generator to write the JSON metadata of this assembly's shared-kernel types once, for every module
/// that reaches them: <c>[assembly: SharedJsonMetadata]</c> (ADR-0180).
/// </summary>
/// <remarks>
/// <para>
/// The generator writes <c>{RootNamespace}.ElarionSharedJsonMetadata</c>, a <c>JsonSerializerContext</c> describing every
/// public type of the assembly that lies under no module and that it can describe, with every type those reach, and
/// announces it with <see cref="SharedJsonContextAttribute"/>. A module, in this assembly or in one that references it,
/// leaves the types it covers out of its own generated metadata and contributes it instead, so a type twenty modules
/// reach is described once.
/// </para>
/// <para>
/// The assembly must reference the <c>Elarion</c> package, whose generator writes the metadata. An assembly that holds
/// many public types the modules never serialize gets metadata for those as well; keep the shared contract types in an
/// assembly of their own, or announce a hand-written context with <see cref="SharedJsonContextAttribute"/> instead.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class SharedJsonMetadataAttribute : Attribute;
