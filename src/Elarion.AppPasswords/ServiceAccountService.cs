using Elarion.Abstractions;

namespace Elarion.AppPasswords;

/// <summary>The <see cref="IServiceAccounts"/> over the registered <see cref="IServiceAccountStore"/>.</summary>
/// <param name="store">Where the service accounts are kept.</param>
/// <param name="timeProvider">The clock of the creation time and the time of disabling.</param>
internal sealed class ServiceAccountService(IServiceAccountStore store, TimeProvider timeProvider) : IServiceAccounts {
    public async ValueTask<Result<ServiceAccount>> CreateAsync(ServiceAccountDetails details,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(details);
        details = details.Checked(nameof(details));
        var account = new ServiceAccount {
            Id = Guid.CreateVersion7(),
            Name = details.Name,
            Description = details.Description,
            Roles = details.Roles,
            CreatedAt = timeProvider.GetUtcNow(),
        };
        return await store.TryAddAsync(account, cancellationToken).ConfigureAwait(false) ? account : NameTaken(details);
    }

    public async ValueTask<Result<ServiceAccount>> UpdateAsync(Guid id, ServiceAccountDetails details,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(details);
        details = details.Checked(nameof(details));
        var outcome = await store.UpdateAsync(id, details, cancellationToken).ConfigureAwait(false);
        if (outcome == ServiceAccountUpdateOutcome.NameTaken) return NameTaken(details);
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
        return await store.SetDisabledAsync(id, timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false)
            ? Result.Success()
            : NotFound(id);
    }

    public async ValueTask<Result> EnableAsync(Guid id, CancellationToken cancellationToken = default) {
        return await store.SetDisabledAsync(id, null, cancellationToken).ConfigureAwait(false)
            ? Result.Success()
            : NotFound(id);
    }

    public async ValueTask<Result> DeleteAsync(Guid id, CancellationToken cancellationToken = default) {
        return await store.DeleteAsync(id, cancellationToken).ConfigureAwait(false) ? Result.Success() : NotFound(id);
    }

    private static AppError NotFound(Guid id) {
        return AppError.NotFound($"No service account '{id}' exists.", ServiceAccountErrorCodes.NotFound);
    }

    private static AppError NameTaken(ServiceAccountDetails details) {
        return AppError.Conflict($"Another service account is named '{details.Name}'.",
            ServiceAccountErrorCodes.NameTaken);
    }
}
