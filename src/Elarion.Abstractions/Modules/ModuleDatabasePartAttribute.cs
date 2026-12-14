using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Modules;

/// <summary>
/// Declares, on an <see cref="AppModuleAttribute"/> class, the module part that holds the module's store and migration
/// scripts for one database (ADR-0209): one attribute per database the module supports. The module reaches its data
/// through an <c>internal</c> <c>[RequiredPort]</c>, and each declared part implements it; the generators make the
/// module's internals visible to every declared part, so the project lists no <c>InternalsVisibleTo</c> of its own.
/// </summary>
/// <remarks>
/// <para>
/// A host references the module and the part for its database. One on a SQL database refuses to start, before it
/// migrates, when the module has no part for it, when the part for its database is not referenced (naming it), when it
/// references the part for another database, or parts for two, and when a referenced part's version is not the
/// module's. A host on <c>UseInMemory()</c> runs no migrations and is not refused.
/// </para>
/// <para>
/// A module that declares database parts names no database itself (<see cref="AppModuleAttribute.Database"/>), and
/// declares one part per database, by its assembly name (<c>ELMOD031</c>).
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [AppModule("TimeTracking", Schema = "time_tracking")]
/// [ModuleDatabasePart(ElarionDatabaseKind.PostgreSql, "Suite.TimeTracking.PostgreSql")]
/// [ModuleDatabasePart(ElarionDatabaseKind.Sqlite, "Suite.TimeTracking.Sqlite")]
/// public static partial class TimeTrackingModule;
///
/// [RequiredPort]
/// internal interface ITimeEntryStore { ValueTask&lt;TimeEntryRow?&gt; FindAsync(long id, CancellationToken ct); }
///
/// // Suite.TimeTracking.Sqlite
/// [assembly: ModulePart("TimeTracking")]
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class ModuleDatabasePartAttribute(ElarionDatabaseKind database, string assembly) : Attribute {
    /// <summary>The database the part's store and migration scripts are written for.</summary>
    public ElarionDatabaseKind Database { get; } = database;

    /// <summary>The part's assembly name (<c>Suite.TimeTracking.Sqlite</c>), which is its package's id when it ships as one.</summary>
    public string Assembly { get; } = assembly;

    /// <summary>
    /// The part's public key, in hexadecimal, when the module is strong-named: the generated <c>InternalsVisibleTo</c>
    /// of a strong-named assembly names its friend with its full public key. <see langword="null"/> for an assembly
    /// that is not strong-named.
    /// </summary>
    public string? PublicKey { get; init; }
}
