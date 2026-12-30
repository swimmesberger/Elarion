using Elarion.Abstractions.Hosting;
using Elarion.Abstractions;

namespace Elarion.AppPasswords;

/// <summary>
/// Creates, changes, disables and deletes service accounts (ADR-0256): principals for machines that call the application
/// as themselves. An administrator's handlers call it; the account's app passwords are created, rotated and revoked
/// through <see cref="IAppPasswords"/> with <see cref="AppPasswordOwner.ServiceAccount(Guid)"/>.
/// </summary>
/// <remarks>
/// Each call commits on its own, independent of the caller's transaction, as <see cref="IAppPasswords"/> does. A service
/// account is no user of the application: it does not appear in the user store and cannot sign in without an app password.
/// </remarks>
/// <example>
/// <code>
/// var created = await serviceAccounts.CreateAsync(new ServiceAccountDetails {
///     Name = "build-server", Description = "Publishes releases", Roles = ["release-robot"],
/// }, ct);
/// if (!created.IsSuccess) return created.Error;          // service_account.name_taken
/// var issued = await appPasswords.CreateAsync(AppPasswordOwner.ServiceAccount(created.Value.Id),
///     "Release workflow", AppPasswordScope.Api(ElarionPermissions.Releases.Publish), cancellationToken: ct);
/// </code>
/// </example>
[UsesCapability(ElarionCapability.AppPasswords)]
public interface IServiceAccounts {
    /// <summary>
    /// Creates a service account, enabled and without an app password. Fails with
    /// <see cref="ServiceAccountErrorCodes.NameTaken"/> (a conflict) when another one has the name, ignoring case.
    /// </summary>
    /// <param name="details">Its name, its description and what it may do.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentException">A value of <paramref name="details"/> is empty where it may not be, or too long.</exception>
    ValueTask<Result<ServiceAccount>> CreateAsync(ServiceAccountDetails details, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the details of a service account; its next request holds the new roles and permissions. Fails with
    /// <see cref="ServiceAccountErrorCodes.NotFound"/> or <see cref="ServiceAccountErrorCodes.NameTaken"/>.
    /// </summary>
    /// <param name="id">The service account.</param>
    /// <param name="details">The values that replace the stored ones, all of them: one that is left out gets its default.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentException">A value of <paramref name="details"/> is empty where it may not be, or too long.</exception>
    ValueTask<Result<ServiceAccount>> UpdateAsync(Guid id, ServiceAccountDetails details,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The same for details that are based on a <see cref="ServiceAccount.Version"/>, so that a right somebody took away since does
    /// not come back. Fails also with <see cref="ServiceAccountErrorCodes.Changed"/> (a conflict) when the account has another version.
    /// </summary>
    /// <param name="id">The service account.</param>
    /// <param name="version">The version the caller read.</param>
    /// <param name="details">The values that replace the stored ones, all of them.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentException">A value of <paramref name="details"/> is empty where it may not be, or too long.</exception>
    ValueTask<Result<ServiceAccount>> UpdateAsync(Guid id, long version, ServiceAccountDetails details,
        CancellationToken cancellationToken = default);

    /// <summary>The service account with <paramref name="id"/>, or null.</summary>
    ValueTask<ServiceAccount?> FindAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Every service account, disabled ones included, by name.</summary>
    ValueTask<IReadOnlyList<ServiceAccount>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Disables a service account: from the next request on, every app password it owns is refused. They stay stored and
    /// work again after <see cref="EnableAsync"/>. Disabling a disabled one changes nothing and succeeds. Fails with
    /// <see cref="ServiceAccountErrorCodes.NotFound"/>.
    /// </summary>
    ValueTask<Result> DisableAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Enables a disabled service account. Fails with <see cref="ServiceAccountErrorCodes.NotFound"/>.</summary>
    ValueTask<Result> EnableAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a service account and every app password it owns. What the application recorded under its id keeps the id.
    /// Fails with <see cref="ServiceAccountErrorCodes.NotFound"/>.
    /// </summary>
    ValueTask<Result> DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}

/// <summary>
/// Where service accounts are kept (ADR-0256). A store of app passwords that serves service accounts implements it beside
/// <see cref="IAppPasswordStore"/>, because deleting an account deletes its app passwords and a verification reads both.
/// </summary>
[UsesCapability(ElarionCapability.AppPasswords)]
public interface IServiceAccountStore {
    /// <summary>Adds <paramref name="account"/>.</summary>
    /// <returns><see langword="false"/> when another one has its name, ignoring case.</returns>
    ValueTask<bool> TryAddAsync(ServiceAccount account, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the name, the description, the roles, the permissions and whether app passwords are allowed of the service
    /// account <paramref name="id"/>, and nothing else, so an account that is disabled meanwhile stays disabled. Adds one to <see cref="ServiceAccount.Version"/>.
    /// </summary>
    /// <param name="id">The service account.</param>
    /// <param name="details">The new values.</param>
    /// <param name="version">The version the account must have, checked in the same step as the write; null for any.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    ValueTask<ServiceAccountUpdateOutcome> UpdateAsync(Guid id, ServiceAccountDetails details, long? version,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets when the account was disabled, or enables it with null. An account that is disabled already keeps its time. Adds one to
    /// <see cref="ServiceAccount.Version"/> when it changed something.
    /// </summary>
    /// <returns><see langword="false"/> when no account has the id.</returns>
    ValueTask<bool> SetDisabledAsync(Guid id, DateTimeOffset? disabledAt, CancellationToken cancellationToken = default);

    /// <summary>The service account with <paramref name="id"/>, or null.</summary>
    ValueTask<ServiceAccount?> FindAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Every service account, by name.</summary>
    ValueTask<IReadOnlyList<ServiceAccount>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes the service account and every app password it owns, in one step.</summary>
    /// <returns><see langword="false"/> when no account has the id.</returns>
    ValueTask<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}

/// <summary>What <see cref="IServiceAccountStore.UpdateAsync"/> did.</summary>
public enum ServiceAccountUpdateOutcome {
    /// <summary>The values were replaced.</summary>
    Updated = 0,

    /// <summary>No service account has the id.</summary>
    NotFound = 1,

    /// <summary>Another service account has the name, ignoring case.</summary>
    NameTaken = 2,

    /// <summary>The account has another version than the one the call names. Nothing changed.</summary>
    Changed = 3,
}
