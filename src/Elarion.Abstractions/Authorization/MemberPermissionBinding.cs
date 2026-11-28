namespace Elarion.Abstractions.Authorization;

/// <summary>
/// Binds a <see cref="RequirePermissionForAttribute"/> on a handler to a zero-reflection, typed accessor that reads the
/// request member and maps its enum value to the permission it requires. Emitted by the source generator (one per
/// <c>[RequirePermissionFor]</c>) and supplied to the authorization decorator next to the
/// <see cref="ResourceRequirementBinding{TRequest}"/>s: the member is read as compile-checked C# (<c>r =&gt; r.Kind
/// switch { … }</c>), never resolved by reflection at run time.
/// </summary>
/// <typeparam name="TRequest">The handler request type.</typeparam>
/// <param name="member">The request member path, for logs.</param>
/// <param name="permissionSelector">
/// Reads the member from a request and returns the composed permission its value names, or <see langword="null"/>
/// for a null member or a value the enum does not declare.
/// </param>
/// <param name="anyOf">Permissions any one of which satisfies the requirement instead.</param>
public sealed class MemberPermissionBinding<TRequest>(
    string member,
    Func<TRequest, string?> permissionSelector,
    IReadOnlyList<string>? anyOf = null) {
    /// <summary>The request member path the permission is read from.</summary>
    public string Member { get; } = member;

    /// <summary>Reads the member from a request and maps its value to a permission (a generated typed accessor).</summary>
    public Func<TRequest, string?> PermissionSelector { get; } = permissionSelector;

    /// <summary>Permissions any one of which satisfies the requirement instead of the member's.</summary>
    public IReadOnlyList<string> AnyOf { get; } = anyOf ?? [];

    /// <summary>The requirement for one request: the permission its member names, plus <see cref="AnyOf"/>.</summary>
    public MemberPermissionRequirement Resolve(TRequest request) {
        return new MemberPermissionRequirement(Member, PermissionSelector(request), AnyOf);
    }
}
