using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Sql;

/// <summary>
/// The scoped session on the <b>catalog</b>: the store that belongs to no tenant (ADR-0160). It holds what cannot belong
/// to one tenant, such as which tenants exist and which tenants a login may enter, and the framework stores that live
/// there (the scheduling claims, the role leases, app passwords, device identity). The statement methods of the tier
/// run on it as on <see cref="ISqlSession"/>, through their common base <see cref="ISqlStatementSession"/>, but neither
/// session converts to the other: a method that asks for the catalog cannot be given a tenant's store, and the reverse.
/// </summary>
/// <remarks>
/// <para>
/// On a host with one database the catalog is that database, and this is the same session as
/// <see cref="ISqlSession"/>: its statements join the scope's unit of work. On a store per tenant the catalog is a
/// database of its own (<see cref="SqlServiceCollectionExtensions.AddElarionSqlOwnStoreDatabase"/>), and this session is
/// not the unit of work: there is no transaction across two databases, so each statement commits on its own. Several
/// statements that must commit together open a transaction on the <see cref="ISqlOwnStoreDatabase"/>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class Workspaces(ISqlOwnStoreSession catalog) {
///     public Task&lt;List&lt;Workspace&gt;&gt; ListAsync(CancellationToken ct) =&gt;
///         catalog.QueryAsync&lt;Workspace&gt;($"{Workspace.Select} ORDER BY name", ct);   // a [SqlRecord] of the catalog
/// }
/// </code>
/// </example>
public interface ISqlOwnStoreSession : ISqlStatementSession;
