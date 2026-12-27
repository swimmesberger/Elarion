namespace Elarion.Sql;

/// <summary>
/// Declares, on a partial class, which rows of the <see cref="SqlRecordAttribute">[SqlRecord]</see>
/// <typeparamref name="TRecord"/> a caller may see or change (ADR-0287). The generator completes the class with
/// <c>Allows(user, operation)</c>, the predicate a list query splices, and the module's registration adds the point check
/// of <c>[RequireResource(typeof(TRecord))]</c> over the same rule.
/// </summary>
/// <remarks>
/// <para>
/// <b>The rule.</b> A row is allowed when it meets every <b>scope</b> (<see cref="TenantProperty"/>,
/// <see cref="Require"/>) and at least one <b>grant</b> (<see cref="OwnerProperty"/>, <see cref="Shared"/>,
/// <see cref="Allow"/>). A filter without a grant allows every row of its scope. A caller who is not authenticated is
/// allowed nothing, and so is one without the tenant claim when there is a <see cref="TenantProperty"/>.
/// </para>
/// <para>
/// <b>Nothing applies it for you.</b> A list is filtered because its statement names <c>Allows</c>; a list that forgets it
/// returns every row. Cover each list with a test that asserts a hidden row is absent.
/// </para>
/// <para>
/// The columns are named with the table (<c>contacts.owner_id</c>). A statement that gives the table an alias passes it:
/// <c>ContactAccess.Allows(user, ResourceOperation.Read, "c")</c>.
/// </para>
/// </remarks>
/// <typeparam name="TRecord">The record whose rows are authorized, a <c>[SqlRecord]</c> of the same project.</typeparam>
/// <example>
/// <code>
/// [SqlResourceFilter&lt;Contact&gt;(
///     OwnerProperty = nameof(Contact.OwnerId),
///     TenantProperty = nameof(Contact.TenantId),
///     Shared = true,
///     BypassPermission = "contacts.manage",
///     Allow = [nameof(GroupMembers)])]
/// public sealed partial class ContactAccess {
///     private static SqlStatement GroupMembers(SqlResourceRequest&lt;Contact&gt; request) =>
///         request.TryGetUserId&lt;Guid&gt;(out var userId)
///             ? new($"""
///                    EXISTS (SELECT 1 FROM contact_groups g JOIN group_members m ON m.group_id = g.group_id
///                            WHERE g.contact_id = {request.Column(Contact.SqlColumns.Id)} AND m.user_id = {userId})
///                    """)
///             : SqlRows.None;
/// }
///
/// // the list
/// var contacts = await db.QueryAsync&lt;Contact&gt;(
///     $"{Contact.Select} WHERE {ContactAccess.Allows(user, ResourceOperation.Read)} AND category = {category}", ct);
///
/// // the point check, by the same rule
/// [RequireResource(typeof(Contact), Operation = "update", Id = nameof(Command.Id))]
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class SqlResourceFilterAttribute<TRecord> : Attribute {
    /// <summary>
    /// The property that holds the owner's user id, a grant: a row is allowed when the column equals the caller's
    /// <c>UserId</c>. A <see cref="Guid"/>, <see cref="string"/>, <see cref="int"/> or <see cref="long"/>, or a type whose
    /// converter stores one of these; it may be nullable, and a row without an owner is then nobody's.
    /// </summary>
    public string? OwnerProperty { get; init; }

    /// <summary>
    /// The property that holds the tenant, a scope: the column of every allowed row equals the caller's claim
    /// <see cref="TenantClaimType"/>. The same types as <see cref="OwnerProperty"/>.
    /// </summary>
    public string? TenantProperty { get; init; }

    /// <summary>The claim the tenant is read from; <c>"tenant"</c> by default.</summary>
    public string TenantClaimType { get; init; } = "tenant";

    /// <summary>
    /// Whether a share grants a row: one that <c>IResourceGrantStore</c> recorded for the caller's user id or one of its
    /// roles, for the operation asked. Needs <c>Elarion.Authorization.PostgreSql</c>, which keeps the shares.
    /// </summary>
    public bool Shared { get; init; }

    /// <summary>
    /// The resource type the shares are recorded under; the record's full type name by default, as for
    /// <c>[RequireResource]</c>.
    /// </summary>
    public string? ResourceTypeName { get; init; }

    /// <summary>
    /// The property an id names a row by: what <c>[RequireResource]</c> passes and what a share's resource id is the text
    /// of. The record's <see cref="SqlKeyAttribute">[SqlKey]</see> by default. A record whose key has several columns
    /// names the one that identifies a row within the filter's scope.
    /// </summary>
    public string? IdProperty { get; init; }

    /// <summary>
    /// A permission whose holders need no grant: they are allowed every row of their scope. The scopes stay.
    /// </summary>
    public string? BypassPermission { get; init; }

    /// <summary>A role whose members need no grant, as <see cref="BypassPermission"/>. Either one bypasses.</summary>
    public string? BypassRole { get; init; }

    /// <summary>
    /// Further grants, by the names of static methods of the class:
    /// <c>static SqlStatement Name(SqlResourceRequest&lt;TRecord&gt; request)</c>. A row is allowed when the predicate one of
    /// them answers holds; <see cref="SqlRows.None"/> grants nothing, <see cref="SqlRows.All"/> every row of the scope.
    /// </summary>
    public string[] Allow { get; init; } = [];

    /// <summary>
    /// Further scopes, by the names of static methods of the same shape as <see cref="Allow"/>: every allowed row meets
    /// each of them, for a caller who bypasses the grants too.
    /// </summary>
    public string[] Require { get; init; } = [];

    /// <summary>
    /// Whether the filter is the point check of <typeparamref name="TRecord"/>. Set it to <see langword="false"/> on a
    /// filter that only another one uses, or that states one right among several.
    /// </summary>
    public bool Register { get; init; } = true;
}
