namespace Elarion.AppPasswords;

/// <summary>
/// The claims the app-password authentication scheme adds to the principal it signs in, so a DAV dispatcher or a
/// handler can tell an app-password request apart and check a feed token's calendar.
/// </summary>
public static class AppPasswordClaimTypes {
    /// <summary>The id of the app password the request authenticated with: <c>elarion:app_password_id</c>.</summary>
    public const string Id = "elarion:app_password_id";

    /// <summary>The <see cref="AppPasswordScope.Value"/> of that app password: <c>elarion:app_password_scope</c>.</summary>
    public const string Scope = "elarion:app_password_scope";

    /// <summary>
    /// Whether the caller is a person or a service account: <c>elarion:principal_kind</c>, with the value
    /// <see cref="UserKind"/> or <see cref="ServiceAccountKind"/> (ADR-0256). Read it with
    /// <see cref="AppPasswordCurrentUserExtensions.IsServiceAccount"/>.
    /// </summary>
    public const string PrincipalKind = "elarion:principal_kind";

    /// <summary>
    /// The <see cref="AppPasswordHolder.Kind"/> of what uses the app password for its owner:
    /// <c>elarion:app_password_holder_kind</c> (ADR-0266). Only on an app password with a holder; read it with
    /// <see cref="AppPasswordCurrentUserExtensions.GetAppPasswordHolder"/>.
    /// </summary>
    public const string HolderKind = "elarion:app_password_holder_kind";

    /// <summary>The <see cref="AppPasswordHolder.Id"/> of that holder: <c>elarion:app_password_holder_id</c>.</summary>
    public const string HolderId = "elarion:app_password_holder_id";

    /// <summary>
    /// That Elarion's store verified the app password, and not a check of the application's own:
    /// <c>elarion:app_password_stored</c>. Only then does the store say when what the app password opened ends (spec 0141).
    /// </summary>
    public const string Stored = "elarion:app_password_stored";

    /// <summary>
    /// The roles the service account had at the sign-in, one to a line: <c>elarion:service_account_roles</c>. A role of the
    /// principal that is not among them is the application's, and no account can lose it.
    /// </summary>
    public const string ServiceAccountRoles = "elarion:service_account_roles";

    /// <summary>
    /// The permissions the service account itself had at the sign-in, one to a line: <c>elarion:service_account_permissions</c>.
    /// A permission of the principal that is not among them comes from a role or from the application, and no account can lose it.
    /// </summary>
    public const string ServiceAccountPermissions = "elarion:service_account_permissions";

    /// <summary>The <see cref="PrincipalKind"/> of a person: <c>user</c>.</summary>
    public const string UserKind = "user";

    /// <summary>The <see cref="PrincipalKind"/> of a service account: <c>service-account</c>.</summary>
    public const string ServiceAccountKind = "service-account";
}
