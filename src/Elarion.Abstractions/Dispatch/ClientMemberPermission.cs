namespace Elarion.Abstractions.Dispatch;

/// <summary>
/// One member-scoped permission (<c>[RequirePermissionFor]</c>) as a client may know it: which request member names the
/// resource, the permission each of its enum values requires, and the permissions that satisfy it instead. Written by
/// the generated handler registration with CLR names; the RPC schema export writes it with the wire names.
/// </summary>
public sealed record ClientMemberPermission {
    private static readonly IReadOnlyDictionary<string, string> NoPermissions = new Dictionary<string, string>();

    /// <summary>The request member path, as CLR property names separated by dots (e.g. <c>"Owner.Kind"</c>).</summary>
    public required string Member { get; init; }

    /// <summary>The permission each enum member requires, by the enum member's CLR name.</summary>
    public IReadOnlyDictionary<string, string> Permissions { get; init; } = NoPermissions;

    /// <summary>Permissions any one of which satisfies the requirement whatever the member holds.</summary>
    public IReadOnlyList<string> AnyOf { get; init; } = [];
}
