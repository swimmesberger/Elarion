using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.MultiTenancy;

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
/// The operations see what <see cref="IAuditTrailReader"/> sees for the caller: in a tenant the entries made in it, and in the
/// system scope every entry of the store. In a host with tenants a caller who is in none needs the permission
/// <see cref="AllTenants"/> beside that of the operation, and sees every entry with it. It is in the set
/// <c>auditTrail:readAllTenants</c> alone, so neither of the other two gives it.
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
[DeclarePermission("auditTrail", "allTenants")]
[PermissionSet("read", "Look at the audit trail",
    Description = "Search the audit trail, and read an entry with the values that were changed. Changes nothing; each look is "
                  + "recorded.",
    Permissions = [AuditTrailModule.List, AuditTrailModule.Get, AuditTrailModule.Status])]
[PermissionSet("operate", "Look at and export the audit trail",
    Description = "Search the audit trail, read an entry, and take a range of entries away as a file. Each is recorded.",
    Permissions = [AuditTrailModule.List, AuditTrailModule.Get, AuditTrailModule.Status, AuditTrailModule.Export])]
[PermissionSet("readAllTenants", "See the audit entries of every tenant",
    Description = "For people who work for the whole application and not in a tenant, beside one of the other sets, which say "
                  + "whether they look or also export. Never for a role that people of a tenant have.",
    Permissions = [AuditTrailModule.AllTenants])]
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

    /// <summary>
    /// The permission to read the entries of every tenant, for a person who works for the whole application and is in no tenant.
    /// It goes beside the permission of an operation and allows none by itself. A caller in a tenant sees that tenant's entries,
    /// with or without it, and a host without tenants does not ask for it.
    /// </summary>
    /// <remarks>
    /// A person whose tenant could not be told is in no tenant as well, so a role that people of a tenant have must not hold it.
    /// </remarks>
    public const string AllTenants = "auditTrail.allTenants";

    /// <summary>The resource the entries of these operations name.</summary>
    internal const string Resource = "auditTrail";

    /// <summary>The transports of the module's operations: the operation wire, connections and MCP; never an agent's tool.</summary>
    internal const OperationTransports Transports = OperationTransports.Rpc | OperationTransports.Connection | OperationTransports.Mcp;

    /// <summary>
    /// Why the caller may read no entry: they are in no tenant and may not read those of all (FR-023); <see langword="null"/>
    /// for a caller who may.
    /// </summary>
    internal static AppError? OutsideTenant(IServiceProvider services) {
        return PostgreSqlAuditTrailReader.IsOutsideTenant(services) && !MayReadAllTenants(services)
            ? AppError.Forbidden(
                "The call is in no tenant, and the caller may not read the audit entries of all tenants. Repeat it in a tenant, or have "
                + $"the permission {AllTenants} granted.", AuditTrailErrors.TenantRequired)
            : null;
    }

    /// <summary>
    /// Declares that the read spans every tenant, for a caller in no tenant who may read them all; <see langword="null"/> for any
    /// other, who reads what their scope is in.
    /// </summary>
    internal static IDisposable? EnterAllTenants(IServiceProvider services) {
        return PostgreSqlAuditTrailReader.IsOutsideTenant(services) && MayReadAllTenants(services)
            ? ((ITenantContext)services.GetService(typeof(ITenantContext))!).SystemScope()
            : null;
    }

    // An authorizer of an application's own may come without a checker, and then nobody is known to hold it.
    private static bool MayReadAllTenants(IServiceProvider services) {
        return services.GetService(typeof(IPermissionChecker)) is IPermissionChecker permissions && permissions.Holds(AllTenants);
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
