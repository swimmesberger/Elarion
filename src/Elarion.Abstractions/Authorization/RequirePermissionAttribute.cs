namespace Elarion.Abstractions.Authorization;

/// <summary>
/// Requires the current principal to hold permission to perform <paramref name="verb"/> on
/// <paramref name="resource"/> — the Kubernetes-RBAC <c>(resource, verb)</c> shape. This is sugar for
/// <c>[RequireClaim(permissionClaimType, "{resource}.{verb}")]</c> over the configured permission claim type
/// (see <see cref="AuthorizationOptions.PermissionClaimType"/>, default <c>"permission"</c>). With <see cref="AnyOf"/>,
/// holding any one of those permissions satisfies the requirement as well.
/// </summary>
/// <remarks>
/// <para>
/// The enforced permission string is composed as <c>{resource}{<see cref="Separator"/>}{verb}</c> (e.g.
/// <c>properties.read</c>), so the principal's <c>permission</c> claims use that same format. The two axes drive
/// the generated <c>ElarionPermissions.ByResource</c>/<c>ByVerb</c> groupings, so role policy can grant "every
/// read" or "every verb on properties" without a string-suffix convention. The verb vocabulary is open — use the
/// <see cref="Verbs"/> constants for the common set, or any string (Kubernetes allows custom verbs too).
/// </para>
/// <para>
/// Several <c>[RequirePermission]</c> on one handler must all be satisfied; the alternatives of one are named in
/// <see cref="AnyOf"/>. Only the permission of the constructor joins the owning module's permission catalog: an
/// alternative is another operation's permission, usually another module's, and one that no handler requires is declared
/// with <see cref="DeclarePermissionAttribute"/>. The schema exports the alternatives in the method's <c>requires</c>
/// (<c>anyOfPermissions</c>), so the client's <c>canCall</c> decides them. An alternative the generator cannot read is
/// the build error <c>ELAUTH010</c>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [RequirePermission("properties", Verbs.Read)]   // requires the "properties.read" permission
/// public sealed class ListProperties : IHandler&lt;ListProperties.Query, Result&lt;…&gt;&gt; { … }
///
/// // The catalogue both screens pick from: "costTypes.read" or "supplierInvoices.read" is enough.
/// [RequirePermission("costTypes", Verbs.Read, AnyOf = [ElarionPermissions.SupplierInvoices.Read])]
/// public sealed class ListCostTypes : IHandler&lt;ListCostTypes.Query, Result&lt;…&gt;&gt; { … }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = true)]
public sealed class RequirePermissionAttribute(string resource, string verb) : Attribute {
    /// <summary>The separator between resource and verb in the composed permission string.</summary>
    public const string Separator = ".";

    /// <summary>The resource the permission applies to (e.g. <c>"properties"</c>).</summary>
    public string Resource { get; } = resource;

    /// <summary>The verb/action the permission grants (e.g. <c>"read"</c>); see <see cref="Verbs"/>.</summary>
    public string Verb { get; } = verb;

    /// <summary>The composed permission string checked against the principal's claims (<c>{Resource}.{Verb}</c>).</summary>
    public string Permission { get; } = resource + Separator + verb;

    /// <summary>
    /// Permissions any one of which satisfies the requirement instead of <see cref="Permission"/>
    /// (<c>{resource}.{verb}</c> each, for example <c>ElarionPermissions.Settings.Read</c>).
    /// </summary>
    public string[]? AnyOf { get; init; }
}
