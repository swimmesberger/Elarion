namespace Elarion.Abstractions.Serialization;

/// <summary>
/// Asks Elarion's generator to write the JSON metadata of this assembly's shared-kernel types once, for every module
/// that reaches them: <c>[assembly: SharedJsonMetadata]</c> (ADR-0180, ADR-0187).
/// </summary>
/// <remarks>
/// <para>
/// The generator writes <c>{RootNamespace}.ElarionSharedJsonMetadata</c>, a <c>JsonSerializerContext</c> describing the
/// assembly's shared roots with every type those reach, and announces it with <see cref="SharedJsonContextAttribute"/>.
/// A module, in this assembly or in one that references it, leaves the types it covers out of its own generated
/// metadata and contributes it instead, so a type twenty modules reach is described once.
/// </para>
/// <para>
/// The roots depend on whether the assembly holds modules. With modules, they are the types under no module that its
/// modules' contracts reach, computed in the same compilation, so an entity, a configuration class or a service is no
/// root unless a contract reaches it. Without modules (a shared-kernel library, which cannot see the modules that will
/// reach it), they are its public types under no module that can be contracts: enums, and classes and records that
/// hold a public property or declare derived types, that are not generated, and that neither derive from a
/// <c>System</c> or <c>Microsoft</c> type nor implement a <c>Microsoft</c> interface (an EF Core <c>DbContext</c> or
/// <c>IEntityTypeConfiguration&lt;T&gt;</c>).
/// </para>
/// <para>
/// The assembly must reference the <c>Elarion</c> package, whose generator writes the metadata. A library without
/// modules that also holds data types the modules never serialize (entities) gets metadata for those as well; keep the
/// shared contract types in an assembly of their own, or announce a hand-written context with
/// <see cref="SharedJsonContextAttribute"/> instead.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class SharedJsonMetadataAttribute : Attribute;
