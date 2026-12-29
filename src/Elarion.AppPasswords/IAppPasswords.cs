using Elarion.Abstractions.Hosting;
using Elarion.Abstractions;

namespace Elarion.AppPasswords;

/// <summary>
/// Issues, lists, rotates, revokes and verifies app passwords (ADR-0111): credentials a person creates in the application
/// for a calendar app (<see cref="AppPasswordScope.Dav"/>), for the feed of one calendar
/// (<see cref="AppPasswordScope.CalendarFeed(string, string)"/>), for a script that calls the application's operations
/// (<see cref="AppPasswordScope.Api(IEnumerable{string})"/>, ADR-0237), or for what the application defines
/// (<see cref="AppPasswordScope.Application"/>). A service account (<see cref="IServiceAccounts"/>) owns them too
/// (ADR-0256). Management is the application's: it calls this from its own-account handlers with the current user's id,
/// and from an administrator's handlers with any <see cref="AppPasswordOwner"/>.
/// </summary>
/// <example>
/// <code>
/// Result&lt;AppPasswordIssued&gt; issued = await appPasswords.CreateAsync(user.UserId, "iPhone", AppPasswordScope.Dav, ct);
/// if (!issued.IsSuccess) return issued.Error;            // app_password.limit_reached
/// return new CreatedAppPassword(issued.Value.Password.Id, issued.Value.Secret);   // shown once
/// </code>
/// </example>
[UsesCapability(ElarionCapability.AppPasswords)]
public interface IAppPasswords {
    /// <summary>
    /// Creates an app password for <paramref name="userId"/> and returns it with its secret, the only time the secret
    /// is readable. Fails with <see cref="AppPasswordErrorCodes.LimitReached"/> (a conflict) when the user already
    /// holds <see cref="AppPasswordOptions.MaxPerUser"/> app passwords. The password is stored when this returns,
    /// independent of the caller's transaction.
    /// </summary>
    /// <param name="userId">The owner, a person, as <c>ICurrentUser.UserId</c>.</param>
    /// <param name="name">A name the user recognises, 1 to <see cref="AppPasswordOptions.MaxNameLength"/> characters.</param>
    /// <param name="scope">What the password may be used for.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentException"><paramref name="userId"/> or <paramref name="name"/> is empty, or one of them is too long (<see cref="AppPasswordOptions.MaxUserIdLength"/>, <see cref="AppPasswordOptions.MaxNameLength"/>).</exception>
    ValueTask<Result<AppPasswordIssued>> CreateAsync(string userId, string name, AppPasswordScope scope,
        CancellationToken cancellationToken = default) {
        return CreateAsync(AppPasswordOwner.User(userId), name, scope, null, cancellationToken);
    }

    /// <summary>
    /// Creates an app password as the other overload does, with the settings of <paramref name="options"/>: an expiry and a
    /// holder.
    /// Also fails with <see cref="AppPasswordErrorCodes.InvalidExpiry"/> when the expiry is not after now, and, for an
    /// API scope, with <see cref="AppPasswordErrorCodes.UnknownPermission"/> when it names a permission or permission set
    /// no enabled module declares. The user's expired app passwords are removed first, so they do not count toward
    /// <see cref="AppPasswordOptions.MaxPerUser"/>.
    /// </summary>
    /// <param name="userId">The owner, a person, as <c>ICurrentUser.UserId</c>.</param>
    /// <param name="name">A name the user recognises, 1 to <see cref="AppPasswordOptions.MaxNameLength"/> characters.</param>
    /// <param name="scope">What the password may be used for.</param>
    /// <param name="options">The optional settings.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentException"><paramref name="userId"/> or <paramref name="name"/> is empty, or one of them is too long.</exception>
    ValueTask<Result<AppPasswordIssued>> CreateAsync(string userId, string name, AppPasswordScope scope,
        AppPasswordCreateOptions options, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(options);
        return CreateAsync(AppPasswordOwner.User(userId), name, scope, options, cancellationToken);
    }

    /// <summary>
    /// Creates an app password for <paramref name="owner"/>, a person or a service account, with the failures of the other
    /// overloads. Also fails with <see cref="ServiceAccountErrorCodes.NotFound"/> for a service account that does not exist.
    /// One created for a disabled service account works once the account is enabled.
    /// </summary>
    /// <param name="owner">The person or the service account.</param>
    /// <param name="name">A name the owner recognises, 1 to <see cref="AppPasswordOptions.MaxNameLength"/> characters.</param>
    /// <param name="scope">What the password may be used for.</param>
    /// <param name="options">The optional settings, or null.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty, or it or the user id is too long.</exception>
    ValueTask<Result<AppPasswordIssued>> CreateAsync(AppPasswordOwner owner, string name, AppPasswordScope scope,
        AppPasswordCreateOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Lists the app passwords of the person <paramref name="userId"/>, oldest first, without their secrets.</summary>
    ValueTask<IReadOnlyList<AppPasswordInfo>> ListAsync(string userId, CancellationToken cancellationToken = default) {
        return ListAsync(AppPasswordOwner.User(userId), cancellationToken);
    }

    /// <summary>
    /// Lists the app passwords of <paramref name="owner"/>, oldest first, without their secrets. A replaced one is listed
    /// with <see cref="AppPasswordInfo.ReplacedAt"/> beside its successor.
    /// </summary>
    ValueTask<IReadOnlyList<AppPasswordInfo>> ListAsync(AppPasswordOwner owner, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists app passwords whoever owns them, by id, a page at a time: for an administrator. It checks no owner, so guard the
    /// handler that calls it with a permission of its own.
    /// </summary>
    /// <param name="query">Whose, after which one, and how many; null for the first 100 of all.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="AppPasswordQuery.Limit"/> is not 1 to <see cref="AppPasswordQuery.MaxLimit"/>.</exception>
    ValueTask<IReadOnlyList<AppPasswordInfo>> ListAllAsync(AppPasswordQuery? query = null,
        CancellationToken cancellationToken = default);

    /// <summary>Rotates an app password of the person <paramref name="userId"/>, as the other overload does.</summary>
    ValueTask<Result<AppPasswordIssued>> RotateAsync(string userId, Guid id, AppPasswordRotateOptions? options = null,
        CancellationToken cancellationToken = default) {
        return RotateAsync(AppPasswordOwner.User(userId), id, options, cancellationToken);
    }

    /// <summary>
    /// Replaces the app password <paramref name="id"/> of <paramref name="owner"/> by a successor with the same name, scope
    /// and holder, and returns the successor with its secret, the only time it is readable (ADR-0256). The replaced one keeps
    /// working for the overlap, <see cref="AppPasswordOptions.RotationOverlap"/> unless <paramref name="options"/> says
    /// otherwise, so its clients can switch one after the other; <see cref="AppPasswordIssued.Replaced"/> says until when.
    /// </summary>
    /// <remarks>
    /// Fails with <see cref="AppPasswordErrorCodes.NotFound"/>; with <see cref="AppPasswordErrorCodes.AlreadyReplaced"/> (a
    /// conflict) for one that was rotated before, also when two calls rotate the same one at once; with
    /// <see cref="AppPasswordErrorCodes.LimitReached"/> (a conflict) when the owner already holds
    /// <see cref="AppPasswordOptions.MaxPerUser"/> replaced ones that still work, or
    /// <see cref="AppPasswordOptions.MaxHeldPerUser"/> when the app password has a holder; and with
    /// <see cref="AppPasswordErrorCodes.InvalidExpiry"/>. An expired app password can be rotated while it is listed; nothing
    /// overlaps then.
    /// </remarks>
    /// <param name="owner">The person or the service account.</param>
    /// <param name="id">The app password to replace.</param>
    /// <param name="options">The overlap and the successor's expiry, or null for the defaults.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentOutOfRangeException">The overlap is negative or longer than <see cref="AppPasswordOptions.MaxRotationOverlap"/>.</exception>
    /// <example>
    /// <code>
    /// // A planned replacement: the old secret works for another day.
    /// var issued = await appPasswords.RotateAsync(user.UserId, id, cancellationToken: ct);
    /// // The secret leaked: it stops now, and so does every one it replaced.
    /// issued = await appPasswords.RotateAsync(user.UserId, id, new AppPasswordRotateOptions { Overlap = TimeSpan.Zero }, ct);
    /// </code>
    /// </example>
    ValueTask<Result<AppPasswordIssued>> RotateAsync(AppPasswordOwner owner, Guid id,
        AppPasswordRotateOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes (deletes) the app password <paramref name="id"/> of the person <paramref name="userId"/>, as the other
    /// overload does.
    /// </summary>
    ValueTask<Result> RevokeAsync(string userId, Guid id, CancellationToken cancellationToken = default) {
        return RevokeAsync(AppPasswordOwner.User(userId), id, cancellationToken);
    }

    /// <summary>
    /// Revokes (deletes) the app password <paramref name="id"/> of <paramref name="owner"/>, and with it those it replaced;
    /// the next request with any of them is refused. Revoking a replaced one ends only that one, which cuts its overlap
    /// short. Fails with <see cref="AppPasswordErrorCodes.NotFound"/> when no such password belongs to the owner, which is
    /// also the answer for another owner's password.
    /// </summary>
    ValueTask<Result> RevokeAsync(AppPasswordOwner owner, Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes the app password <paramref name="id"/> whoever owns it, as <c>RevokeAsync</c> does: for an administrator. It
    /// checks no owner, so guard the handler that calls it with a permission of its own.
    /// </summary>
    ValueTask<Result> RevokeAnyAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes every app password of the person <paramref name="userId"/> with <paramref name="holder"/>, as the other
    /// overload does.
    /// </summary>
    ValueTask<int> RevokeAllAsync(string userId, AppPasswordHolder holder, CancellationToken cancellationToken = default) {
        return RevokeAllAsync(AppPasswordOwner.User(userId), holder, cancellationToken);
    }

    /// <summary>
    /// Revokes (deletes) every app password of <paramref name="owner"/> with <paramref name="holder"/>, replaced ones
    /// included: the end of an agent session (ADR-0266). The next request with any of them is refused.
    /// </summary>
    /// <param name="owner">The person or the service account.</param>
    /// <param name="holder">What used the app passwords.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many were revoked. Zero is no failure: the holder may never have got one.</returns>
    /// <example>
    /// <code>
    /// await appPasswords.RevokeAllAsync(user.UserId, new AppPasswordHolder("agent-session", session.Id.ToString()), ct);
    /// </code>
    /// </example>
    ValueTask<int> RevokeAllAsync(AppPasswordOwner owner, AppPasswordHolder holder,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes every app password with <paramref name="holder"/> whoever owns it, as <c>RevokeAllAsync</c> does: for an
    /// administrator. It checks no owner, so guard the handler that calls it with a permission of its own. One created while
    /// this runs may remain: stop issuing to the holder first.
    /// </summary>
    /// <returns>How many were revoked.</returns>
    ValueTask<int> RevokeAnyAsync(AppPasswordHolder holder, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks <paramref name="secret"/> against the store and returns its match when it exists, has not expired and its
    /// scope equals <paramref name="requiredScope"/>; <see langword="null"/> otherwise. Records the use at most once per
    /// <see cref="AppPasswordOptions.LastUseInterval"/>.
    /// </summary>
    ValueTask<AppPasswordMatch?> VerifyAsync(string secret, AppPasswordScope requiredScope,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(requiredScope);
        return VerifyAsync(secret, requiredScope.Equals, cancellationToken);
    }

    /// <summary>
    /// Checks <paramref name="secret"/> as the other overload does, accepting any scope of <paramref name="requiredKind"/>.
    /// A feed URL holds only the token, so a feed request is checked for <see cref="AppPasswordScopeKind.CalendarFeed"/>
    /// and the calendar is read from the match's scope. <see cref="AppPasswordScopeKind.Application"/> matches nothing: ask
    /// for an application scope by its name.
    /// </summary>
    ValueTask<AppPasswordMatch?> VerifyAsync(string secret, AppPasswordScopeKind requiredKind,
        CancellationToken cancellationToken = default) {
        return requiredKind == AppPasswordScopeKind.Application
            ? ValueTask.FromResult<AppPasswordMatch?>(null)
            : VerifyAsync(secret, scope => scope.Kind == requiredKind, cancellationToken);
    }

    /// <summary>
    /// Checks <paramref name="secret"/> as the other overloads do, accepting the scopes <paramref name="accepts"/> answers
    /// <see langword="true"/> for; no use is recorded for one it refuses. An app password of a disabled service account is
    /// refused.
    /// </summary>
    /// <param name="secret">The secret the client sent.</param>
    /// <param name="accepts">Whether the caller takes an app password of a scope.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <example>
    /// <code>
    /// var match = await appPasswords.VerifyAsync(secret, scope =&gt; scope.Name == "registry", ct);
    /// </code>
    /// </example>
    ValueTask<AppPasswordMatch?> VerifyAsync(string secret, Func<AppPasswordScope, bool> accepts,
        CancellationToken cancellationToken = default);
}
