namespace Elarion.Abstractions.Authorization;

/// <summary>
/// Declares, on a partial class, which rows of <typeparamref name="TEntity"/> a caller may see or change (ADR-0095,
/// ADR-0287). The declaration is the same on both data paths; the type decides which one completes the class: a
/// <c>[SqlRecord]</c> gets the rule as a SQL predicate of <c>Elarion.Sql</c>, any other type is an EF Core entity and gets
/// an <c>IQueryAuthorizer&lt;TEntity&gt;</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>The rule.</b> A row is allowed when it meets every <b>scope</b> (<see cref="TenantProperty"/>, <see cref="Require"/>)
/// and at least one <b>grant</b> (<see cref="OwnerProperty"/>, <see cref="Shared"/>, <see cref="Allow"/>). A filter without a
/// grant allows every row of its scope. A caller who is not authenticated is allowed nothing, and so is one without the
/// tenant claim when there is a <see cref="TenantProperty"/>. At least one rule must be declared.
/// </para>
/// <para>
/// <b>Nothing applies it to a list for you.</b> A list is filtered because its query names the filter: on Elarion.Sql the
/// statement splices <c>ContactAccess.Allows(user, operation)</c>, on EF Core the query calls
/// <c>source.WhereAuthorized(authorizer, currentUser)</c> before paging. A list that forgets it returns every row.
/// <c>[RequireResource(typeof(TEntity))]</c> asks the same rule about one row; its check comes with the filter on
/// Elarion.Sql and is registered with <c>AddElarionResourceFilterCheck</c> on EF Core.
/// </para>
/// <para>
/// <b>On EF Core</b> a filter with only field rules (<see cref="OwnerProperty"/>/<see cref="TenantProperty"/>) is stateless,
/// so the generator also exposes a static <c>Specification</c> singleton you can pass to <c>WhereAuthorized</c> without DI.
/// A filter that sets <see cref="Shared"/> consults the grants table, so it is a <b>scoped service</b> with no static
/// accessor — inject <c>IQueryAuthorizer&lt;TEntity&gt;</c> instead. A rule the properties cannot express is a further member
/// (<see cref="Allow"/>, <see cref="Require"/>), or is composed around the generated filter with
/// <see cref="QueryAuthorizers"/>.
/// </para>
/// </remarks>
/// <typeparam name="TEntity">The type whose rows are authorized: a <c>[SqlRecord]</c> of the same project, or an EF Core
/// entity.</typeparam>
/// <example>
/// <code>
/// [ResourceFilter&lt;Contact&gt;(OwnerProperty = nameof(Contact.OwnerId), TenantProperty = nameof(Contact.TenantId))]
/// public sealed partial class ContactAccess;
///
/// // a list on Elarion.Sql
/// var contacts = await db.QueryAsync&lt;Contact&gt;(
///     $"{Contact.Select} WHERE {ContactAccess.Allows(user, ResourceOperation.Read)} AND category = {category}", ct);
///
/// // a list on EF Core
/// var page = await db.Contacts
///     .WhereAuthorized(ContactAccess.Specification, currentUser)
///     .ToKeysetPageAsync(request, RecentContacts.Definition, c =&gt; new ContactDto(c.Id));
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ResourceFilterAttribute<TEntity> : Attribute {
    /// <summary>
    /// The property that holds the owner's user id, a <b>grant</b>: a row is allowed when it equals the caller's
    /// <c>UserId</c>. A <see cref="System.Guid"/>, <see cref="string"/>, <see cref="int"/> or <see cref="long"/>; on
    /// Elarion.Sql also a type whose converter stores one of these, and it may be nullable: a row without an owner is then
    /// nobody's.
    /// </summary>
    public string? OwnerProperty { get; init; }

    /// <summary>
    /// The property that holds the tenant id, a <b>scope</b>: every allowed row has the caller's tenant claim in it (see
    /// <see cref="TenantClaimType"/>). The same types as <see cref="OwnerProperty"/>.
    /// </summary>
    public string? TenantProperty { get; init; }

    /// <summary>
    /// The claim type the tenant value is read from when <see cref="TenantProperty"/> is set. Defaults to
    /// <c>"tenant"</c>.
    /// </summary>
    public string TenantClaimType { get; init; } = "tenant";

    /// <summary>
    /// Whether a share is a <b>grant</b>: a row is also allowed when the resource-grants table records a share with the
    /// caller — the user, or any of their roles — for the operation asked. It is an indexed correlated <c>EXISTS</c>, so
    /// role sharing is filtered in the database. The project references <c>Elarion.Authorization.PostgreSql</c> for a SQL
    /// record and <c>Elarion.Authorization.EntityFrameworkCore</c> for an EF Core entity.
    /// </summary>
    /// <remarks>
    /// The operation narrows only the shares; the scope and owner rules hold for every operation. On Elarion.Sql it is
    /// always stated; <c>WhereAuthorized</c> <b>defaults to <c>Read</c></b>. On EF Core this makes the generated filter a
    /// <b>scoped service</b> (it injects the grants source), so consume it via an injected
    /// <c>IQueryAuthorizer&lt;TEntity&gt;</c> rather than a static <c>Specification</c>.
    /// </remarks>
    public bool Shared { get; init; }

    /// <summary>
    /// The resource type the shares are recorded under (e.g. <c>"Contact"</c>), for the <see cref="Shared"/> rule. On
    /// Elarion.Sql it is the type's full name by default, as for <c>[RequireResource]</c>; an EF Core filter with
    /// <see cref="Shared"/> has to name it.
    /// </summary>
    public string? ResourceTypeName { get; init; }

    /// <summary>
    /// The property an id names a row by: what a share's resource id is the text of and, on Elarion.Sql, what
    /// <c>[RequireResource]</c> passes. By default the <c>[SqlKey]</c> of a SQL record, and <c>Id</c> of an EF Core entity. A
    /// record whose key has several columns names the one that identifies a row within the filter's scope.
    /// </summary>
    public string? IdProperty { get; init; }

    /// <summary>
    /// A permission whose holders see every row <b>of their scope</b> — the "holds <c>contacts.manage</c>, sees all"
    /// rule: for such a caller the grants (<see cref="OwnerProperty"/>, <see cref="Shared"/>, <see cref="Allow"/>) are
    /// lifted, while the scopes still apply (and still fail closed without a tenant claim). Only a filter without a scope
    /// becomes unrestricted. A caller holds it as <c>ICurrentUser.HoldsPermission</c> answers: by the host's grants, with
    /// permission sets expanded, or by a permission claim, as the default permission checker decides; the inverse on EF
    /// Core lists the claim holders and the members of the roles granted it (ADR-0217). A permission is
    /// <c>"{resource}.{verb}"</c>, as <c>[RequirePermission]</c> spells it. <see langword="null"/> grants no bypass.
    /// </summary>
    /// <remarks>
    /// The bypass is part of this filter, so everything that reads the filter sees it: the list query, and the
    /// <c>[RequireResource]</c> point check of the filter. The grants-only point check knows neither the owner column nor
    /// this permission.
    /// </remarks>
    public string? BypassPermission { get; init; }

    /// <summary>
    /// A role whose members see every row <b>of their scope</b> — <see cref="BypassPermission"/> for hosts whose
    /// administrators are a role rather than a permission. The same rules apply: the grants are lifted, the scopes stay.
    /// With both set, either one bypasses. <see langword="null"/> grants no bypass.
    /// </summary>
    public string? BypassRole { get; init; }

    /// <summary>
    /// Further grants, by the names of static members of the class: a row is allowed when one of them holds. What a member
    /// answers belongs to the data path.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For a SQL record it is a method, <c>static SqlStatement Name(SqlResourceRequest&lt;TEntity&gt; request)</c>, that
    /// answers a predicate; <c>SqlRows.None</c> grants nothing, <c>SqlRows.All</c> every row of the scope.
    /// </para>
    /// <para>
    /// For an EF Core entity it is a property or field typed <c>IQueryAuthorizer&lt;TEntity&gt;</c>, stated with
    /// <see cref="QueryAuthorizers"/>. The filter composes it with its own rules, so the list, the point check and the
    /// inverse all follow it; a part without an inverse (<see cref="QueryAuthorizers.From{TEntity}"/>) refuses that one.
    /// </para>
    /// </remarks>
    public string[] Allow { get; init; } = [];

    /// <summary>
    /// Further scopes, by the names of static members of the same shape as <see cref="Allow"/>: every allowed row meets
    /// each of them, for a caller who bypasses the grants too.
    /// </summary>
    public string[] Require { get; init; } = [];

    /// <summary>
    /// Whether the module's registration takes the filter up: as the point check of a SQL record, and as the
    /// <c>IQueryAuthorizer&lt;TEntity&gt;</c> of an EF Core entity. Defaults to <see langword="true"/>. Set it to
    /// <see langword="false"/> on a filter that is only a <b>building block</b> of another rule
    /// (<see cref="QueryAuthorizers.AnyOf{TEntity}"/>, or <c>Allows</c> spliced by a method of another filter), or that
    /// states one right among several — otherwise the building block is what the point check resolves, which is only part
    /// of the rule.
    /// </summary>
    /// <remarks>
    /// The generated registration only fills a gap (<c>TryAdd</c>): what the application registers itself — in a module's
    /// <c>ConfigureServices</c>, or in the host before or after <c>AddElarion</c> — is the one that resolves.
    /// <see cref="Register"/> <c>= false</c> says so at the declaration, and is required when two filters are declared for
    /// one type (ELMOD007).
    /// </remarks>
    public bool Register { get; init; } = true;
}
