namespace Elarion.Abstractions.Modules;

/// <summary>
/// Publishes relations of a module's schema as its read surface (ADR-0171): the views, or tables, that other modules
/// may read and join in the application's one database. Every other relation of the module's schema stays private, so
/// the module can change it without telling anyone. Put it on the <see cref="AppModuleAttribute">[AppModule]</see>
/// class, or, for a module with a contract assembly, on that assembly beside
/// <see cref="ModuleContractsAttribute">[assembly: ModuleContracts]</see>: a module that reads the surface sees it
/// through the contract it references.
/// </summary>
/// <remarks>
/// <para>
/// Each name is schema-qualified (<c>billing.invoices</c>) and in the module's own schema; the module's migrations create
/// the relation. A read surface is the read half of the module's public API, beside its operations, its module
/// contract, its integration events and its ports, and is held like one: it is read-only (a write goes through the
/// module's operations or contract, and a write another module makes to it is reported, <c>ELMOD021</c>), it has no
/// version suffix (a change is made by the owner's migration, the readers adapt in the same change, and the build of the
/// application checks every reader against the new shape), and it carries no authorization of its own (the handler
/// that reads it is guarded by its own permission; the view exposes data to modules, never to callers).
/// </para>
/// <para>
/// A module that reads a relation of the surface depends on its owner: the dependency is derived at build time from the
/// schema-qualified names its SQL text and its records name, so its migration stream runs after the owner's and the
/// host refuses to start without the owner. A read of a relation outside the surface is reported (<c>ELMOD020</c>).
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [AppModule("Billing", Schema = "billing")]
/// [ReadSurface("billing.invoices", "billing.customers")]
/// public static partial class BillingModule;
///
/// // or, in Billing's contract assembly
/// [assembly: ModuleContracts("Billing")]
/// [assembly: ReadSurface("billing.invoices", "billing.customers")]
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly, AllowMultiple = true, Inherited = false)]
public sealed class ReadSurfaceAttribute(params string[] relations) : Attribute {
    /// <summary>The published relations, each <c>schema.name</c>, in the module's schema.</summary>
    public IReadOnlyList<string> Relations { get; } = relations;
}
