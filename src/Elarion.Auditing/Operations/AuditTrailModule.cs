using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;
using Elarion.StoreDoors;

namespace Elarion.Auditing.PostgreSql.Operations;

/// <summary>
/// The AuditTrail module (spec 0164): the operations with which a person searches the audit trail, reads an entry and takes a
/// range away. A host has it when it names it (<c>[assembly: OptInModules("AuditTrail")]</c>, ADR-0317) and keeps an audit
/// trail; each operation requires the permission of its own name, which no role holds until the host grants it, alone or
/// through the sets <c>auditTrail:read</c> and <c>auditTrail:operate</c> (<c>ElarionPermissionSets.AuditTrail.Read</c>,
/// <c>ElarionPermissionSets.AuditTrail.Operate</c>).
/// </summary>
/// <remarks>
/// <para>
/// No operation changes or deletes an entry. Every read leaves an entry of its own that names what was looked for, each page
/// of a list included; the list leaves these entries out until they are asked for.
/// </para>
/// <para>
/// The operations see what <see cref="IAuditTrailReader"/> sees for the caller: the trail of the store the call is in. Where the host keeps
/// several stores a call in none of them is refused, and one in the application's own store reads the trail kept there.
/// </para>
/// <para>
/// They are on the operation wire, over connections and on MCP, and never an agent's own tool; the export is an HTTP route,
/// because it is a file.
/// </para>
/// <para>
/// Without the module there are no operations and no permissions, and recording, retention, sealing and
/// <see cref="IAuditTrailReader"/> work.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [assembly: OptInModules("AuditTrail")]
///
/// builder.AddElarion(elarion =&gt; elarion.UseAuthorization(grants =&gt; grants
///     .Grant("auditor", ElarionPermissionSets.AuditTrail.Operate)    // look and export
///     .Grant("support", AuditTrailModule.List)));                    // who and when, without the changed values
/// </code>
/// </example>
[AppModule("AuditTrail", OptIn = true)]
[PermissionSet("read", "Look at the audit trail",
    Description = "Search the audit trail, and read an entry with the values that were changed. Changes nothing; each look is "
                  + "recorded.",
    Permissions = [AuditTrailModule.List, AuditTrailModule.Get, AuditTrailModule.Status])]
[PermissionSet("operate", "Look at and export the audit trail",
    Description = "Search the audit trail, read an entry, and take a range of entries away as a file. Each is recorded.",
    Permissions = [AuditTrailModule.List, AuditTrailModule.Get, AuditTrailModule.Status, AuditTrailModule.Export])]
public static partial class AuditTrailModule {
    /// <summary>The largest page <c>auditTrail.list</c> answers: 100 entries. A larger <see cref="ListAuditTrail.Size"/> is clamped to it.</summary>
    public const int MaxPageSize = PostgreSqlAuditTrailReader.MaxPageSize;

    /// <summary>The longest time <c>auditTrail.export</c> takes: 366 days.</summary>
    public const int MaxExportDays = 366;

    /// <summary>The operation <c>auditTrail.list</c>, and its permission: the entries that match a filter, a page at a time.</summary>
    public const string List = "auditTrail.list";

    /// <summary>The operation <c>auditTrail.get</c>, and its permission: one entry with its changed values and its seal.</summary>
    public const string Get = "auditTrail.get";

    /// <summary>The operation <c>auditTrail.status</c>, and its permission: whether the trail is sealed and how far it reaches.</summary>
    public const string Status = "auditTrail.status";

    /// <summary>The operation <c>auditTrail.export</c>, and its permission: the entries of a time as a CSV file.</summary>
    public const string Export = "auditTrail.export";

    /// <summary>The resource the entries of these operations name.</summary>
    internal const string Resource = "auditTrail";

    /// <summary>The transports of the module's operations: the operation wire, connections and MCP; never an agent's tool.</summary>
    internal const OperationTransports Transports = OperationTransports.Rpc | OperationTransports.Connection | OperationTransports.Mcp;

    /// <summary>
    /// Why the caller may read no entry: the call is in none of the host's stores (FR-023); <see langword="null"/> for
    /// one that is.
    /// </summary>
    internal static AppError? OutsideStore(IServiceProvider services) {
        return StoreDoor.Refuse(services, "audit trail", AuditTrailErrors.StoreRequired);
    }

    /// <summary>Names what was looked for in the entry of the read (FR-008).</summary>
    internal static void Describe(IAuditScope audit, AuditTrailFilter filter, DateTimeOffset? from) {
        Add("resource", filter.Resource);
        Add("resourceId", filter.ResourceId);
        Add("userId", filter.UserId);
        Add("from", from?.ToUniversalTime().ToString("O"));
        Add("before", filter.Before?.ToUniversalTime().ToString("O"));
        Add("action", filter.Action);
        Add("outcome", filter.Outcome?.ToString());
        Add("traceId", filter.TraceId);
        if (filter.IncludeReads is true) Add("includeReads", "true");

        void Add(string name, string? value) {
            if (value is not null) audit.AddDetail(name, value);
        }
    }
}
