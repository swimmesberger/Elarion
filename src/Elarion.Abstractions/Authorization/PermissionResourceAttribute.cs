namespace Elarion.Abstractions.Authorization;

/// <summary>
/// Names the permission resource an enum member stands for, so a <see cref="RequirePermissionForAttribute"/> on a
/// handler can compose the permission (<c>{resource}.{verb}</c>) from the value a request carries.
/// </summary>
/// <remarks>
/// Every member of an enum a <c>[RequirePermissionFor]</c> reads must carry one; a member without it is the build error
/// <c>ELAUTH009</c>, so a new record kind cannot reach a gated handler without a decision about its permission. The
/// resource is the same string <see cref="RequirePermissionAttribute"/> takes as its first argument.
/// </remarks>
/// <example>
/// <code>
/// public enum RecordKind {
///     [PermissionResource("properties")] Property,
///     [PermissionResource("tenants")] Tenant
/// }
/// </code>
/// </example>
/// <param name="resource">The permission resource, for example <c>"properties"</c>.</param>
[AttributeUsage(AttributeTargets.Field, Inherited = false, AllowMultiple = false)]
public sealed class PermissionResourceAttribute(string resource) : Attribute {
    /// <summary>The permission resource this enum member stands for (e.g. <c>"properties"</c>).</summary>
    public string Resource { get; } = resource;
}
