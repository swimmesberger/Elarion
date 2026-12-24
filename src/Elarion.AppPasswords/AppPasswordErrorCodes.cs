namespace Elarion.AppPasswords;

/// <summary>The stable codes of the <c>AppError</c>s <see cref="IAppPasswords"/> returns (ADR-0111).</summary>
public static class AppPasswordErrorCodes {
    /// <summary>
    /// The owner already holds <see cref="AppPasswordOptions.MaxPerUser"/> app passwords without a holder, or
    /// <see cref="AppPasswordOptions.MaxHeldPerUser"/> with one, or, for a rotation, that many replaced ones that still
    /// work; a conflict whose data is an <see cref="AppPasswordLimitReachedData"/>.
    /// </summary>
    public const string LimitReached = "app_password.limit_reached";

    /// <summary>No app password with that id belongs to the owner; a not-found, also for another owner's id.</summary>
    public const string NotFound = "app_password.not_found";

    /// <summary>
    /// The app password to rotate was replaced already; a conflict. Rotate the one that replaced it,
    /// <see cref="AppPasswordInfo.ReplacedById"/>.
    /// </summary>
    public const string AlreadyReplaced = "app_password.already_replaced";

    /// <summary>
    /// An API scope names a permission or permission set no enabled module declares; a validation error whose data is an
    /// <see cref="AppPasswordUnknownPermissionData"/>. Nothing is stored.
    /// </summary>
    public const string UnknownPermission = "app_password.unknown_permission";

    /// <summary>The expiry is not after now; a validation error. Nothing is stored.</summary>
    public const string InvalidExpiry = "app_password.invalid_expiry";
}

/// <summary>
/// The payload of <see cref="AppPasswordErrorCodes.UnknownPermission"/>: the names of the API scope that the permission
/// catalog does not know, in the order the scope gave them.
/// </summary>
public sealed record AppPasswordUnknownPermissionData {
    /// <summary>The unknown permissions and permission sets.</summary>
    public required IReadOnlyList<string> Names { get; init; }
}

/// <summary>
/// The payload of <see cref="AppPasswordErrorCodes.LimitReached"/>: the cap the user reached, so an application words the
/// answer in its own language without reading the options again.
/// </summary>
/// <remarks>
/// A handler that returns the error over JSON-RPC declares
/// <c>[ProducesError(AppPasswordErrorCodes.LimitReached, ErrorKind.Conflict, typeof(AppPasswordLimitReachedData))]</c>, so
/// the payload is in its error contract and its serializer context.
/// </remarks>
public sealed record AppPasswordLimitReachedData {
    /// <summary>
    /// The cap that was reached: <see cref="AppPasswordOptions.MaxPerUser"/>, or
    /// <see cref="AppPasswordOptions.MaxHeldPerUser"/> for an app password with a holder.
    /// </summary>
    public required int MaxPerUser { get; init; }
}
