using Elarion.Abstractions;
using Elarion.Abstractions.Identity;

namespace Elarion.AppPasswords;

/// <summary>The <see cref="IServiceAccounts"/> over the registered <see cref="IServiceAccountStore"/>.</summary>
/// <param name="store">Where the service accounts are kept.</param>
/// <param name="timeProvider">The clock of the creation time and the time of disabling.</param>
/// <param name="signIns">Asked again about an account that changed, at once: each call here commits on its own.</param>
internal sealed class ServiceAccountService(
    IServiceAccountStore store,
    TimeProvider timeProvider,
    IOpenSignIns? signIns = null) : IServiceAccounts {
    public async ValueTask<Result<ServiceAccount>> CreateAsync(ServiceAccountDetails details,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(details);
        details = details.Checked(nameof(details));
        var account = new ServiceAccount {
            Id = Guid.CreateVersion7(),
            Name = details.Name,
            Description = details.Description,
            Roles = details.Roles,
            Permissions = details.Permissions,
            AllowsAppPasswords = details.AllowsAppPasswords,
            CreatedAt = timeProvider.GetUtcNow(),
        };
        return await store.TryAddAsync(account, cancellationToken).ConfigureAwait(false) ? account : NameTaken(details);
    }

    public ValueTask<Result<ServiceAccount>> UpdateAsync(Guid id, ServiceAccountDetails details,
        CancellationToken cancellationToken = default) {
        return UpdateAsync(id, details, null, cancellationToken);
    }

    public ValueTask<Result<ServiceAccount>> UpdateAsync(Guid id, long version, ServiceAccountDetails details,
        CancellationToken cancellationToken = default) {
        return UpdateAsync(id, details, version, cancellationToken);
    }

    private async ValueTask<Result<ServiceAccount>> UpdateAsync(Guid id, ServiceAccountDetails details, long? version,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(details);
        details = details.Checked(nameof(details));
        var outcome = await store.UpdateAsync(id, details, version, cancellationToken).ConfigureAwait(false);
        if (outcome == ServiceAccountUpdateOutcome.NameTaken) return NameTaken(details);
        if (outcome == ServiceAccountUpdateOutcome.Changed)
            return AppError.Conflict("Somebody changed the service account since it was read.", ServiceAccountErrorCodes.Changed);
        // It may have lost a role or a permission, or refuse app passwords now.
        if (outcome == ServiceAccountUpdateOutcome.Updated) signIns?.AskAgain(id.ToString());
        // Read back for the times this call does not set; deleted in between is not found, as before the call.
        var updated = outcome == ServiceAccountUpdateOutcome.Updated
            ? await store.FindAsync(id, cancellationToken).ConfigureAwait(false)
            : null;
        return updated is null ? NotFound(id) : updated;
    }

    public ValueTask<ServiceAccount?> FindAsync(Guid id, CancellationToken cancellationToken = default) {
        return store.FindAsync(id, cancellationToken);
    }

    public ValueTask<IReadOnlyList<ServiceAccount>> ListAsync(CancellationToken cancellationToken = default) {
        return store.ListAsync(cancellationToken);
    }

    public async ValueTask<Result> DisableAsync(Guid id, CancellationToken cancellationToken = default) {
        if (!await store.SetDisabledAsync(id, timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false))
            return NotFound(id);
        signIns?.AskAgain(id.ToString());
        return Result.Success();
    }

    public async ValueTask<Result> EnableAsync(Guid id, CancellationToken cancellationToken = default) {
        return await store.SetDisabledAsync(id, null, cancellationToken).ConfigureAwait(false)
            ? Result.Success()
            : NotFound(id);
    }

    public async ValueTask<Result> DeleteAsync(Guid id, CancellationToken cancellationToken = default) {
        if (!await store.DeleteAsync(id, cancellationToken).ConfigureAwait(false)) return NotFound(id);
        signIns?.AskAgain(id.ToString());
        return Result.Success();
    }

    private static AppError NotFound(Guid id) {
        return AppError.NotFound($"No service account '{id}' exists.", ServiceAccountErrorCodes.NotFound);
    }

    private static AppError NameTaken(ServiceAccountDetails details) {
        return AppError.Conflict($"Another service account is named '{details.Name}'.",
            ServiceAccountErrorCodes.NameTaken);
    }
}
