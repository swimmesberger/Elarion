namespace Elarion.Abstractions.Authorization;

/// <summary>
/// One permission a caller needs (<see cref="RequirePermissionAttribute"/>, or the operation's own): the caller must hold
/// <see cref="Permission"/> or any one of <see cref="AnyOf"/>. Evaluated by an <see cref="IAuthorizer"/> through
/// <see cref="IPermissionChecker"/>.
/// </summary>
/// <param name="Permission">The composed permission (<c>{resource}.{verb}</c>) the requirement names.</param>
public sealed record PermissionRequirement(string Permission) {
    /// <summary>Permissions any one of which satisfies the requirement instead; empty when there is no alternative.</summary>
    public IReadOnlyList<string> AnyOf { get; init; } = [];

    /// <summary>
    /// Every permission any one of which satisfies the requirement: <see cref="Permission"/>, then <see cref="AnyOf"/>.
    /// </summary>
    public IReadOnlyList<string> Permissions => [Permission, .. AnyOf];
}
