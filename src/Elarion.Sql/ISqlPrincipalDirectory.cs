using Elarion.Abstractions.Authorization;

namespace Elarion.Sql;

/// <summary>
/// The stored side of who a principal is, for the SQL tier (ADR-0288): which roles and which claims each principal holds,
/// as statements to put into a statement of one's own. It answers "which principals may access this row", where a gate such
/// as "holds <c>contacts.read</c>" cannot be read off a live <c>ICurrentUser</c>. The LINQ form is
/// <see cref="IPrincipalDirectory{TKey}"/>.
/// </summary>
/// <remarks>
/// <para>
/// A <see cref="ResourceFilterAttribute{TEntity}">[ResourceFilter]</see> over a SQL record reads it in <c>AllowsPrincipal</c>,
/// its rule for any principal (ADR-0292). For a fact no filter states, put the statements into one of your own.
/// </para>
/// <para>
/// <b>The contract is agreement with the live principal</b>, as for <see cref="IPrincipalDirectory{TKey}"/>: for every
/// principal that can sign in, exactly the roles <c>ICurrentUser.IsInRole</c> answers for and the claims
/// <c>ICurrentUser.HasClaim</c> answers for, those of its roles included. A host that adds roles or claims while it builds
/// the principal registers a directory of its own that adds them here too.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // The members of a workspace who may read contacts, by a role or by a claim of their own.
/// var readers = await db.QueryValuesAsync&lt;Guid&gt;(
///     $"""
///      SELECT m.user_id FROM workspace_members m
///      WHERE m.workspace_id = {workspaceId} AND EXISTS (
///          SELECT 1 FROM ({principals.Claims}) held
///          WHERE held.principal_id = m.user_id AND held.type = 'permission' AND held.value = 'contacts.read')
///      """, ct);
/// </code>
/// </example>
/// <typeparam name="TKey">The principal id type, as the rows store it (an owner column, a membership table).</typeparam>
public interface ISqlPrincipalDirectory<TKey>
    where TKey : notnull {
    /// <summary>
    /// A <c>SELECT</c> with a row per principal and role it is in: the columns <c>principal_id</c> and <c>role</c>, the
    /// role's name, compared ordinally as <c>IsInRole</c> does. Use it in parentheses, as a derived table.
    /// </summary>
    SqlStatement Roles { get; }

    /// <summary>
    /// A <c>SELECT</c> with a row per principal and claim it holds, the claims of its roles included: the columns
    /// <c>principal_id</c>, <c>type</c> and <c>value</c>. Use it in parentheses, as a derived table.
    /// </summary>
    SqlStatement Claims { get; }

    /// <summary>
    /// The host's permission grants, with permission sets expanded: a principal holds a permission by a claim, or by a role
    /// these grants give it to (ADR-0217). <see cref="PermissionGrants.None"/> for a host without authorization.
    /// </summary>
    IPermissionGrants Grants { get; }
}
