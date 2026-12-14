using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Modules;

/// <summary>
/// Declares that every type of this assembly belongs to the named module: <c>[assembly: ModulePart("TimeTracking")]</c>
/// on a provider assembly beside the module's own assembly. The part's handlers, services, scheduled jobs, event
/// consumers and the rest are registered and switched with the module, and the modules its types inject are the
/// module's dependencies.
/// </summary>
/// <remarks>
/// <para>
/// A part assembly declares no <see cref="AppModuleAttribute"/> of its own (<c>ELMOD015</c>) and references
/// <c>Elarion</c>, so the generators emit its registrations and publish it in its Elarion manifest; the host
/// bootstrapper calls them inside the module's switch, after the module's own. A host that composes a part without the
/// module it names does not build (<c>ELMOD013</c>).
/// </para>
/// <para>
/// A module written for several databases (ADR-0209) has a part per database: the module reaches its data through an
/// <c>internal</c> <c>[RequiredPort]</c> it declares in its own assembly and makes visible to its parts with
/// <c>InternalsVisibleTo</c>, and each part implements it, carries that database's migration scripts and names the
/// database with <see cref="Database"/>. A host references the part for its database;
/// one that composes a part for another database, or parts for two, refuses to start before it migrates.
/// </para>
/// <para>
/// Its public types are not exports: another module reaches the module through its contract assembly
/// (<see cref="ModuleContractsAttribute"/>), so a public type here is reported (<c>ELMOD011</c>).
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // Acme.TimeTracking.Excel, a provider of the TimeTracking module
/// [assembly: ModulePart("TimeTracking")]
///
/// // Acme.TimeTracking.Sqlite, the module's store and migration scripts for SQLite
/// [assembly: ModulePart("TimeTracking", Database = ElarionDatabaseKind.Sqlite)]
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class ModulePartAttribute(string module) : Attribute {
    /// <summary>The name of the module, as its <see cref="AppModuleAttribute"/> declares it.</summary>
    public string Module { get; } = module;

    /// <summary>
    /// The database the part's stores and migration scripts are written for (ADR-0209). A host on another SQL database
    /// refuses to start before it migrates, and so does a host that composes parts of one module for two databases.
    /// Leaving it out makes no claim: a part whose code does not depend on the database names none.
    /// </summary>
    /// <remarks>The generators read the property where the attribute sets it; its value is meaningless where it does not.</remarks>
    public ElarionDatabaseKind Database { get; init; }
}
