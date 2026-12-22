namespace Elarion.Abstractions.Authorization;

/// <summary>
/// Requires the permission to perform <see cref="Verb"/> on the resource a request member names — a
/// <b>member-scoped permission</b>. The member's value is an enum whose members name their resource with
/// <see cref="PermissionResourceAttribute"/>; the caller needs <c>{resource}.{verb}</c> for the value the request
/// carries, or any one of <see cref="AnyOf"/> instead.
/// </summary>
/// <remarks>
/// <para>
/// Use it where one operation serves several kinds of record and each kind has its own permission: a list of custom
/// fields, notes or documents whose request names the record kind. The gate is enforced in the handler pipeline before
/// the handler runs, like <see cref="RequirePermissionAttribute"/>, and is decided by the same
/// <see cref="IPermissionChecker"/>. An unauthenticated caller is answered <c>Unauthorized</c>, a caller who holds neither
/// the member's permission nor an <see cref="AnyOf"/> permission <c>Forbidden</c>. A null member, a null member on the
/// way to it, or a value the enum does not declare is satisfied only by an <see cref="AnyOf"/> permission (fail closed).
/// </para>
/// <para>
/// The member is referenced by a compile-checked path, never computed (ADR-0012): <c>nameof(Query.Kind)</c>, or a dotted
/// path (<c>nameof(Query.Owner) + "." + nameof(Owner.Kind)</c>). The generator validates the path against the request,
/// requires an enum (or nullable enum) and a <see cref="PermissionResourceAttribute"/> on every enum member, and emits a
/// typed accessor with a <c>switch</c> over the values, so the check uses no reflection. A path that does not resolve is
/// <c>ELAUTH007</c>, a member that is not an enum <c>ELAUTH008</c>, an enum member without a resource <c>ELAUTH009</c>,
/// an argument the generator cannot read <c>ELAUTH010</c>.
/// </para>
/// <para>
/// Several <c>[RequirePermissionFor]</c> on one handler, and one next to the other <c>[Require*]</c> attributes, must all
/// be satisfied. The schema exports the requirement in the method's <c>requires</c> (<c>memberPermissions</c>), and the
/// client's <c>canCall</c> decides it from the call's params; without params it allows only what holds for every value.
/// The mapped permissions do not join the permission catalog by themselves: when no handler requires one, declare it
/// with <see cref="DeclarePermissionAttribute"/>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public enum RecordKind {
///     [PermissionResource("properties")] Property,
///     [PermissionResource("tenants")] Tenant
/// }
///
/// [Operation]
/// [RequirePermissionFor(nameof(Query.Kind), Verbs.Read, AnyOf = [ElarionPermissions.Settings.Read])]
/// public sealed class ListCustomFields : IHandler&lt;ListCustomFields.Query, Result&lt;IReadOnlyList&lt;CustomField&gt;&gt;&gt; {
///     public sealed record Query(RecordKind Kind);
///     …
/// }
/// </code>
/// </example>
/// <param name="member">The request member whose enum value names the resource, as a compile-checked path.</param>
/// <param name="verb">The verb the permission grants on that resource; see <see cref="Verbs"/>.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = true)]
public sealed class RequirePermissionForAttribute(string member, string verb) : Attribute {
    /// <summary>The request member path whose value names the resource (e.g. <c>nameof(Query.Kind)</c>).</summary>
    public string Member { get; } = member;

    /// <summary>The verb the required permission grants on the member's resource (e.g. <c>"read"</c>).</summary>
    public string Verb { get; } = verb;

    /// <summary>
    /// Permissions any one of which satisfies the requirement instead of the member's (<c>{resource}.{verb}</c> each,
    /// for example <c>ElarionPermissions.Settings.Read</c>).
    /// </summary>
    public string[]? AnyOf { get; init; }
}
