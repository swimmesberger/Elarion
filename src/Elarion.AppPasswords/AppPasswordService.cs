using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Microsoft.Extensions.Options;

namespace Elarion.AppPasswords;

/// <summary>The <see cref="IAppPasswords"/> over the registered <see cref="IAppPasswordStore"/>.</summary>
/// <param name="store">Where the passwords are kept.</param>
/// <param name="settings">The cap, the prefix and the last-use interval.</param>
/// <param name="timeProvider">The clock of the creation time, the expiry and the last use.</param>
/// <param name="permissions">
/// The permission catalog an API scope's names are checked against; a host without one knows no name, so it issues no
/// API token.
/// </param>
internal sealed class AppPasswordService(
    IAppPasswordStore store,
    IOptions<AppPasswordOptions> settings,
    TimeProvider timeProvider,
    IPermissionCatalog? permissions = null) : IAppPasswords {
    public async ValueTask<Result<AppPasswordIssued>> CreateAsync(string userId, string name, AppPasswordScope scope,
        AppPasswordCreateOptions options, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(options);
        if (userId.Length > AppPasswordOptions.MaxUserIdLength)
            throw new ArgumentException(
                $"A user id must be at most {AppPasswordOptions.MaxUserIdLength} characters.", nameof(userId));
        if (name.Length > AppPasswordOptions.MaxNameLength)
            throw new ArgumentException(
                $"An app password name must be at most {AppPasswordOptions.MaxNameLength} characters.", nameof(name));

        var now = timeProvider.GetUtcNow();
        if (options.ExpiresAt <= now)
            return AppError.Validation("An app password must expire after now.", AppPasswordErrorCodes.InvalidExpiry);
        if (scope.Kind == AppPasswordScopeKind.Api && UnknownNames(scope) is { Count: > 0 } unknown)
            return AppError.Validation(
                $"No enabled module declares the permission or permission set '{string.Join("', '", unknown)}'.",
                AppPasswordErrorCodes.UnknownPermission,
                new AppPasswordUnknownPermissionData { Names = unknown });

        var configured = settings.Value;
        var secret = AppPasswordSecrets.Generate(configured.SecretPrefix);
        var record = new AppPasswordRecord {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            Name = name,
            Scope = scope,
            Hash = AppPasswordSecrets.ComputeHash(secret),
            CreatedAt = now,
            ExpiresAt = options.ExpiresAt,
        };

        if (!await store.TryAddAsync(record, configured.MaxPerUser, cancellationToken).ConfigureAwait(false))
            return AppError.Conflict(
                $"The user already holds the maximum of {configured.MaxPerUser} app passwords; revoke one first.",
                AppPasswordErrorCodes.LimitReached,
                new AppPasswordLimitReachedData { MaxPerUser = configured.MaxPerUser });

        return new AppPasswordIssued { Password = record.ToInfo(), Secret = secret };
    }

    public ValueTask<IReadOnlyList<AppPasswordInfo>> ListAsync(string userId,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        return store.ListAsync(userId, cancellationToken);
    }

    public async ValueTask<Result> RevokeAsync(string userId, Guid id, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        return await store.RemoveAsync(userId, id, cancellationToken).ConfigureAwait(false)
            ? Result.Success()
            : AppError.NotFound("The app password was not found.", AppPasswordErrorCodes.NotFound);
    }

    public async ValueTask<AppPasswordMatch?> VerifyAsync(string secret, AppPasswordScope requiredScope,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(requiredScope);
        var record = await FindAsync(secret, cancellationToken).ConfigureAwait(false);
        if (record is null || record.Scope != requiredScope) return null;
        return await AcceptAsync(record, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<AppPasswordMatch?> VerifyAsync(string secret, AppPasswordScopeKind requiredKind,
        CancellationToken cancellationToken = default) {
        if (requiredKind == AppPasswordScopeKind.Other) return null;
        var record = await FindAsync(secret, cancellationToken).ConfigureAwait(false);
        if (record is null || record.Scope.Kind != requiredKind) return null;
        return await AcceptAsync(record, cancellationToken).ConfigureAwait(false);
    }

    private ValueTask<AppPasswordRecord?> FindAsync(string secret, CancellationToken cancellationToken) {
        // An empty or oversized credential is refused before any work: the length cap keeps a hostile header from
        // being hashed, and no issued secret is near it.
        if (string.IsNullOrEmpty(secret) || secret.Length > AppPasswordSecrets.MaxSecretLength)
            return ValueTask.FromResult<AppPasswordRecord?>(null);
        return store.FindByHashAsync(AppPasswordSecrets.ComputeHash(secret), cancellationToken);
    }

    // The names of an API scope that no enabled module declares as a permission or a permission set, in scope order.
    private List<string> UnknownNames(AppPasswordScope scope) {
        var unknown = new List<string>();
        foreach (var name in scope.Permissions) {
            var known = permissions is not null
                        && (permissions.Permissions.Contains(name, StringComparer.Ordinal)
                            || permissions.PermissionSets.Any(set => string.Equals(set.Id, name, StringComparison.Ordinal)));
            if (!known) unknown.Add(name);
        }

        return unknown;
    }

    private async ValueTask<AppPasswordMatch?> AcceptAsync(AppPasswordRecord record,
        CancellationToken cancellationToken) {
        var now = timeProvider.GetUtcNow();
        // An expired password is refused like an unknown one, whatever its scope (spec 0081, FR-004).
        if (record.ExpiresAt <= now) return null;
        var staleBefore = now - settings.Value.LastUseInterval;
        // Checked here first so a polling client causes no write within the interval; the store repeats the check in
        // its conditional write, so two nodes that both pass it still write once.
        if (record.LastUsedAt is null || record.LastUsedAt < staleBefore)
            await store.TouchAsync(record.Id, now, staleBefore, cancellationToken).ConfigureAwait(false);
        return new AppPasswordMatch {
            Id = record.Id.ToString(), UserId = record.UserId, Scope = record.Scope, ExpiresAt = record.ExpiresAt,
        };
    }
}
