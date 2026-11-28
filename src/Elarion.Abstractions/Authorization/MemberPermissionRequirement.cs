namespace Elarion.Abstractions.Authorization;

/// <summary>
/// A resolved per-call member-scoped permission (<see cref="RequirePermissionForAttribute"/>): the caller must hold
/// <see cref="Permission"/>, the one the request member's value names, or any one of <see cref="AnyOf"/>. Built by the
/// generated <see cref="MemberPermissionBinding{TRequest}"/> and evaluated by an <see cref="IAuthorizer"/> through
/// <see cref="IPermissionChecker"/>.
/// </summary>
/// <param name="Member">The request member path the permission was read from, for logs.</param>
/// <param name="Permission">
/// The permission the member's value names, or <see langword="null"/> when the member (or a member on the way to it) is
/// null or holds a value the enum does not declare; only <paramref name="AnyOf"/> can satisfy the requirement then.
/// </param>
/// <param name="AnyOf">Permissions any one of which satisfies the requirement instead.</param>
public sealed record MemberPermissionRequirement(string Member, string? Permission, IReadOnlyList<string> AnyOf) {
    /// <summary>
    /// Every permission any one of which satisfies the requirement: <see cref="Permission"/> (when there is one), then
    /// <see cref="AnyOf"/>. Empty means nothing satisfies it, and the requirement denies.
    /// </summary>
    public IReadOnlyList<string> Permissions => Permission is null ? AnyOf : [Permission, .. AnyOf];
}
