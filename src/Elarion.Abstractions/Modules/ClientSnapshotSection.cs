namespace Elarion.Abstractions.Modules;

/// <summary>
/// One section a contributor adds to the client-capability snapshot: its wire name and the type of its payload.
/// <c>AddElarionClientSnapshotContributor</c> registers one per contributor, and the schema export lists them as
/// <c>capabilities.sections</c>, from which the generated client types <c>getSection</c> (ADR-0274).
/// </summary>
/// <param name="Name">The key of the section under <c>sections</c>.</param>
/// <param name="PayloadType">The type the contributor answers.</param>
/// <param name="ContributorType">The contributor that declares the section.</param>
public sealed record ClientSnapshotSection(string Name, Type PayloadType, Type ContributorType);
