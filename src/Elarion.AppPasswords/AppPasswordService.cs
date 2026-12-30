using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Microsoft.Extensions.Options;

namespace Elarion.AppPasswords;

/// <summary>The <see cref="IAppPasswords"/> over the registered <see cref="IAppPasswordStore"/>.</summary>
/// <param name="store">Where the passwords are kept.</param>
/// <param name="settings">The caps, the prefix, the last-use interval and the overlap of a rotation.</param>
/// <param name="timeProvider">The clock of the creation time, the expiry and the last use.</param>
/// <param name="permissions">
/// The permission catalog an API scope's names are checked against; a host without one knows no name, so it issues no
/// API token.
/// </param>
/// <param name="signIns">
/// Asked again about the owner when an app password ends. At once and not after the caller's commit, because a call here
/// commits on its own, whatever becomes of the caller's transaction.
/// </param>
internal sealed class AppPasswordService(
    IAppPasswordStore store,
    IOptions<AppPasswordOptions> settings,
    TimeProvider timeProvider,
    IPermissionCatalog? permissions = null,
    IOpenSignIns? signIns = null) : IAppPasswords {
    public async ValueTask<Result<AppPasswordIssued>> CreateAsync(AppPasswordOwner owner, string name,
        AppPasswordScope scope, AppPasswordCreateOptions? options = null, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(scope);
        if (owner.Id.Length > AppPasswordOptions.MaxUserIdLength)
            throw new ArgumentException(
                $"A user id must be at most {AppPasswordOptions.MaxUserIdLength} characters.", nameof(owner));
        if (name.Length > AppPasswordOptions.MaxNameLength)
            throw new ArgumentException(
                $"An app password name must be at most {AppPasswordOptions.MaxNameLength} characters.", nameof(name));

        var now = timeProvider.GetUtcNow();
        if (options?.ExpiresAt <= now) return InvalidExpiry();
        if (scope.Kind == AppPasswordScopeKind.Api && UnknownNames(scope) is { Count: > 0 } unknown)
            return AppError.Validation(
                $"No enabled module declares the permission or permission set '{string.Join("', '", unknown)}'.",
                AppPasswordErrorCodes.UnknownPermission,
                new AppPasswordUnknownPermissionData { Names = unknown });

        var holder = options?.Holder;
        var maxPerOwner = settings.Value.MaxFor(holder);
        var (record, secret) = NewRecord(owner, name, scope, holder, now, options?.ExpiresAt);
        return await store.AddAsync(record, maxPerOwner, cancellationToken).ConfigureAwait(false) switch {
            AppPasswordStoreOutcome.Stored => new AppPasswordIssued { Password = record.ToInfo(), Secret = secret },
            AppPasswordStoreOutcome.NotFound => AppError.NotFound(
                $"No service account '{owner.Id}' exists.", ServiceAccountErrorCodes.NotFound),
            AppPasswordStoreOutcome.Refused => Refused(),
            _ => LimitReached(
                $"The owner already holds the maximum of {maxPerOwner} app passwords{(holder is null ? "" : " with a holder")}; "
                + "revoke one first.", maxPerOwner),
        };
    }

    public ValueTask<IReadOnlyList<AppPasswordInfo>> ListAsync(AppPasswordOwner owner,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(owner);
        return store.ListAsync(owner, cancellationToken);
    }

    public ValueTask<IReadOnlyList<AppPasswordInfo>> ListAllAsync(AppPasswordQuery? query = null,
        CancellationToken cancellationToken = default) {
        query ??= new AppPasswordQuery();
        if (query.Limit is < 1 or > AppPasswordQuery.MaxLimit)
            throw new ArgumentOutOfRangeException(nameof(query), query.Limit,
                $"A page holds 1 to {AppPasswordQuery.MaxLimit} app passwords.");
        return store.ListAllAsync(query, cancellationToken);
    }

    public async ValueTask<Result<AppPasswordIssued>> RotateAsync(AppPasswordOwner owner, Guid id,
        AppPasswordRotateOptions? options = null, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(owner);
        var configured = settings.Value;
        var overlap = options?.Overlap ?? configured.RotationOverlap;
        if (!AppPasswordOptions.IsOverlap(overlap))
            throw new ArgumentOutOfRangeException(nameof(options), overlap,
                $"An overlap must be 0 to {AppPasswordOptions.MaxRotationOverlap.TotalDays} days.");

        // The name, the scope, the holder and the lifetime of an app password never change, so reading them before the
        // store's atomic step is safe; that step decides again whether it is still there and not replaced.
        var replaced = await store.FindAsync(owner, id, cancellationToken).ConfigureAwait(false);
        if (replaced is null) return NotFound();
        if (replaced.ReplacedAt is not null) return AlreadyReplaced();

        var now = timeProvider.GetUtcNow();
        var expiresAt = options?.ExpiresAt ?? SameLifetime(replaced, now);
        if (expiresAt <= now) return InvalidExpiry();

        var (successor, secret) = NewRecord(owner, replaced.Name, replaced.Scope, replaced.Holder, now,
            expiresAt);
        DateTimeOffset? validUntil = overlap > TimeSpan.Zero ? now + overlap : null;
        var maxReplaced = configured.MaxFor(replaced.Holder);
        var outcome = await store.ReplaceAsync(id, successor, validUntil, maxReplaced, cancellationToken)
            .ConfigureAwait(false);
        if (outcome != AppPasswordStoreOutcome.Stored)
            return outcome switch {
                AppPasswordStoreOutcome.NotFound => NotFound(),
                AppPasswordStoreOutcome.AlreadyReplaced => AlreadyReplaced(),
                AppPasswordStoreOutcome.Refused => Refused(),
                _ => LimitReached(
                    $"The owner already holds {maxReplaced} replaced app passwords that still work; revoke one, "
                    + "or rotate without an overlap.", maxReplaced),
            };

        // With an overlap the replaced one still works; it is found ended within a minute after that.
        if (validUntil is null) signIns?.AskAgain(owner.Id);

        var worksUntil = replaced.ExpiresAt < validUntil ? replaced.ExpiresAt : validUntil;
        return new AppPasswordIssued {
            Password = successor.ToInfo(),
            Secret = secret,
            Replaced = worksUntil > now
                ? replaced with { ExpiresAt = worksUntil, ReplacedAt = now, ReplacedById = successor.Id }
                : null,
        };
    }

    public async ValueTask<Result> RevokeAsync(AppPasswordOwner owner, Guid id,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(owner);
        return await RemoveAsync(owner, id, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<Result> RevokeAnyAsync(Guid id, CancellationToken cancellationToken = default) {
        return RemoveAsync(null, id, cancellationToken);
    }

    private async ValueTask<Result> RemoveAsync(AppPasswordOwner? owner, Guid id, CancellationToken cancellationToken) {
        if (await store.RemoveAsync(owner, id, cancellationToken).ConfigureAwait(false) is not { } removed)
            return NotFound();
        signIns?.AskAgain(removed.Id);
        return Result.Success();
    }

    public ValueTask<int> RevokeAllAsync(AppPasswordOwner owner, AppPasswordHolder holder,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(holder);
        return RemoveHeldAsync(owner, holder, cancellationToken);
    }

    public ValueTask<int> RevokeAnyAsync(AppPasswordHolder holder, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(holder);
        return RemoveHeldAsync(null, holder, cancellationToken);
    }

    private async ValueTask<int> RemoveHeldAsync(AppPasswordOwner? owner, AppPasswordHolder holder,
        CancellationToken cancellationToken) {
        var removed = await store.RemoveHeldAsync(owner, holder, cancellationToken).ConfigureAwait(false);
        if (signIns is not null)
            foreach (var each in removed.Distinct()) signIns.AskAgain(each.Id);
        return removed.Count;
    }

    public async ValueTask<AppPasswordMatch?> VerifyAsync(string secret, Func<AppPasswordScope, bool> accepts,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(accepts);
        // An empty or oversized credential is refused before any work: the length cap keeps a hostile header from
        // being hashed, and no issued secret is near it.
        if (string.IsNullOrEmpty(secret) || secret.Length > AppPasswordSecrets.MaxSecretLength) return null;
        var record = await store.FindByHashAsync(AppPasswordSecrets.ComputeHash(secret), cancellationToken)
            .ConfigureAwait(false);
        if (record is null || !accepts(record.Scope)) return null;

        var now = timeProvider.GetUtcNow();
        // An expired password is refused like an unknown one, whatever its scope (spec 0081, FR-004).
        if (record.ExpiresAt <= now) return null;
        // So is one whose service account is disabled or refuses app passwords, or whose account the store did not return
        // (spec 0094, FR-005; spec 0167, FR-002).
        if (record.PrincipalKind == AppPasswordPrincipalKind.ServiceAccount
            && record.ServiceAccount is not { DisabledAt: null, AllowsAppPasswords: true })
            return null;

        var staleBefore = now - settings.Value.LastUseInterval;
        // Checked here first so a polling client causes no write within the interval; the store repeats the check in
        // its conditional write, so two nodes that both pass it still write once.
        if (record.LastUsedAt is null || record.LastUsedAt < staleBefore)
            await store.TouchAsync(record.Id, now, staleBefore, cancellationToken).ConfigureAwait(false);
        return new AppPasswordMatch {
            Id = record.Id.ToString(), UserId = record.UserId, PrincipalKind = record.PrincipalKind,
            ServiceAccount = record.ServiceAccount, Holder = record.Holder, Scope = record.Scope,
            ExpiresAt = record.ExpiresAt, ReplacedAt = record.ReplacedAt, IsStored = true,
        };
    }

    private (AppPasswordRecord Record, string Secret) NewRecord(AppPasswordOwner owner, string name,
        AppPasswordScope scope, AppPasswordHolder? holder, DateTimeOffset now, DateTimeOffset? expiresAt) {
        var secret = AppPasswordSecrets.Generate(settings.Value.SecretPrefix);
        return (new AppPasswordRecord {
            Id = Guid.CreateVersion7(),
            UserId = owner.Id,
            PrincipalKind = owner.Kind,
            Holder = holder,
            Name = name,
            Scope = scope,
            Hash = AppPasswordSecrets.ComputeHash(secret),
            CreatedAt = now,
            ExpiresAt = expiresAt,
        }, secret);
    }

    // The lifetime the replaced one was created with, counted from now. One created to last practically forever stays so.
    private static DateTimeOffset? SameLifetime(AppPasswordInfo replaced, DateTimeOffset now) {
        if (replaced.ExpiresAt is not { } expiresAt) return null;
        var lifetime = expiresAt - replaced.CreatedAt;
        return lifetime < DateTimeOffset.MaxValue - now ? now + lifetime : DateTimeOffset.MaxValue;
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

    private static AppError InvalidExpiry() {
        return AppError.Validation("An app password must expire after now.", AppPasswordErrorCodes.InvalidExpiry);
    }

    private static AppError NotFound() {
        return AppError.NotFound("The app password was not found.", AppPasswordErrorCodes.NotFound);
    }

    private static AppError AlreadyReplaced() {
        return AppError.Conflict("The app password was replaced already; rotate the one that replaced it.",
            AppPasswordErrorCodes.AlreadyReplaced);
    }

    private static AppError Refused() {
        return AppError.BusinessRule("The service account refuses app passwords.",
            ServiceAccountErrorCodes.AppPasswordsRefused);
    }

    private static AppError LimitReached(string message, int maxPerUser) {
        return AppError.Conflict(message, AppPasswordErrorCodes.LimitReached,
            new AppPasswordLimitReachedData { MaxPerUser = maxPerUser });
    }
}
