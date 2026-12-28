using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Elarion.Sql;
using Microsoft.AspNetCore.Identity;

namespace Elarion.Identity.PostgreSql;

/// <summary>
/// The user store of ASP.NET Core Identity on the SQL session (ADR-0288): every store interface <c>UserManager</c> and
/// <c>SignInManager</c> ask for, but two. It is no <see cref="IQueryableUserStore{TUser}"/>, since the SQL tier runs no
/// LINQ, so <c>UserManager.Users</c> says that it is not supported and the application queries its user record; and no
/// <see cref="IProtectedUserStore{TUser}"/>, so <c>UserManager</c> refuses <c>ProtectPersonalData</c> at once.
/// </summary>
/// <remarks>
/// It implements the interfaces itself: <c>UserStoreBase</c> declares the queryable members, and answers them. A change of
/// a claim, role, login, token or passkey is written by the user's next update, as <see cref="IdentityWrites{T}"/>
/// explains; <c>UserManager</c> always sends one. The scope owns the session, so the store disposes nothing.
/// </remarks>
internal sealed class PostgreSqlUserStore<TUser, TRole, TKey>(
    IdentitySession identitySession,
    IdentityTables tables,
    IdentityRowUpdate<TUser> update,
    IdentityErrorDescriber? describer = null) :
    IUserLoginStore<TUser>,
    IUserClaimStore<TUser>,
    IUserRoleStore<TUser>,
    IUserPasswordStore<TUser>,
    IUserSecurityStampStore<TUser>,
    IUserEmailStore<TUser>,
    IUserLockoutStore<TUser>,
    IUserPhoneNumberStore<TUser>,
    IUserTwoFactorStore<TUser>,
    IUserAuthenticationTokenStore<TUser>,
    IUserAuthenticatorKeyStore<TUser>,
    IUserTwoFactorRecoveryCodeStore<TUser>,
    IUserPasskeyStore<TUser>
    where TUser : IdentityUser<TKey>, ISqlRecord<TUser>
    where TRole : IdentityRole<TKey>, ISqlRecord<TRole>
    where TKey : IEquatable<TKey>, IParsable<TKey> {
    // The names UserStoreBase keeps the authenticator key and the recovery codes under, so that a database the EF Core
    // stores wrote keeps its second factors.
    private const string InternalLoginProvider = "[AspNetUserStore]";
    private const string AuthenticatorKeyTokenName = "AuthenticatorKey";
    private const string RecoveryCodeTokenName = "RecoveryCodes";

    private readonly ISqlStatementSession _db = identitySession.Session;
    private readonly IdentityWrites<TUser> _writes = new(identitySession.Session, update, tables.UserNameIndex);
    private readonly IdentityErrorDescriber _describer = describer ?? new IdentityErrorDescriber();

    // ---- The user row -----------------------------------------------------------------------------

    public async Task<IdentityResult> CreateAsync(TUser user, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        IdentityKeys.Assign<TKey>(user.Id, id => user.Id = id);
        var (outcome, stored) = await _writes.InsertAsync(user, cancellationToken).ConfigureAwait(false);
        // The database assigned a numeric id.
        user.Id = stored.Id;
        return Result(outcome, user);
    }

    public async Task<IdentityResult> UpdateAsync(TUser user, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        var previous = user.ConcurrencyStamp;
        user.ConcurrencyStamp = IdentityKeys.NewStamp();
        var outcome = IdentityWriteOutcome.Stale;
        try {
            outcome = await _writes.UpdateAsync(user, previous, cancellationToken).ConfigureAwait(false);
        }
        finally {
            // Nothing was written: the instance keeps the stamp it was read with.
            if (outcome is not IdentityWriteOutcome.Written) user.ConcurrencyStamp = previous;
        }

        return Result(outcome, user);
    }

    public async Task<IdentityResult> DeleteAsync(TUser user, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        return Result(
            await _writes.DeleteAsync(user, user.Id, user.ConcurrencyStamp, cancellationToken).ConfigureAwait(false), user);
    }

    public async Task<TUser?> FindByIdAsync(string userId, CancellationToken cancellationToken) {
        // An id that is no key is no user's.
        if (!TKey.TryParse(userId, CultureInfo.InvariantCulture, out var id)) return null;

        return await _db.QuerySingleOrDefaultAsync<TUser>($"{TUser.Select} WHERE id = {id}", cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<TUser?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) {
        return _db.QuerySingleOrDefaultAsync<TUser>(
            $"{TUser.Select} WHERE normalized_user_name = {normalizedUserName}", cancellationToken);
    }

    // More than one user with the address throws, as with the EF Core stores: which one signs in must not be chance.
    public Task<TUser?> FindByEmailAsync(string normalizedEmail, CancellationToken cancellationToken) {
        return _db.QuerySingleOrDefaultAsync<TUser>(
            $"{TUser.Select} WHERE normalized_email = {normalizedEmail}", cancellationToken);
    }

    private IdentityResult Result(IdentityWriteOutcome outcome, TUser user) {
        return outcome switch {
            IdentityWriteOutcome.Written => IdentityResult.Success,
            IdentityWriteOutcome.NameTaken => IdentityResult.Failed(_describer.DuplicateUserName(user.UserName ?? "")),
            _ => IdentityResult.Failed(_describer.ConcurrencyFailure())
        };
    }

    // ---- Roles ------------------------------------------------------------------------------------

    public async Task AddToRoleAsync(TUser user, string roleName, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleName);
        var role = await _db.QuerySingleOrDefaultAsync<TRole>(
                       $"{TRole.Select} WHERE normalized_name = {roleName}", cancellationToken).ConfigureAwait(false)
                   ?? throw new InvalidOperationException($"Role {roleName} does not exist.");
        // A concurrent request that added the same role made the user what this one asks for.
        _writes.Hold(user, new SqlStatement(
            $"INSERT INTO {tables.UserRoles} (user_id, role_id) VALUES ({user.Id}, {role.Id}) ON CONFLICT DO NOTHING"));
    }

    public Task RemoveFromRoleAsync(TUser user, string roleName, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleName);
        _writes.Hold(user, new SqlStatement(
            $"""
             DELETE FROM {tables.UserRoles}
             WHERE user_id = {user.Id} AND role_id IN (SELECT id FROM {tables.Roles} WHERE normalized_name = {roleName})
             """));
        return Task.CompletedTask;
    }

    public async Task<IList<string>> GetRolesAsync(TUser user, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        return await _db.QueryValuesAsync<string>(
            $"""
             SELECT r.name FROM {tables.UserRoles} ur JOIN {tables.Roles} r ON r.id = ur.role_id
             WHERE ur.user_id = {user.Id} AND r.name IS NOT NULL ORDER BY r.name
             """, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> IsInRoleAsync(TUser user, string roleName, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentException.ThrowIfNullOrWhiteSpace(roleName);
        return _db.QueryValueAsync<bool>(
            $"""
             SELECT EXISTS (
                 SELECT 1 FROM {tables.UserRoles} ur JOIN {tables.Roles} r ON r.id = ur.role_id
                 WHERE ur.user_id = {user.Id} AND r.normalized_name = {roleName})
             """, cancellationToken);
    }

    public async Task<IList<TUser>> GetUsersInRoleAsync(string roleName, CancellationToken cancellationToken) {
        ArgumentException.ThrowIfNullOrWhiteSpace(roleName);
        return await _db.QueryAsync<TUser>(
            $"""
             {TUser.Select} WHERE id IN (
                 SELECT ur.user_id FROM {tables.UserRoles} ur JOIN {tables.Roles} r ON r.id = ur.role_id
                 WHERE r.normalized_name = {roleName})
             ORDER BY normalized_user_name
             """, cancellationToken).ConfigureAwait(false);
    }

    // ---- Claims -----------------------------------------------------------------------------------

    public async Task<IList<Claim>> GetClaimsAsync(TUser user, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        var rows = await _db.QueryAsync<ClaimRow>(
                $"SELECT claim_type, claim_value FROM {tables.UserClaims} WHERE user_id = {user.Id} ORDER BY id", cancellationToken)
            .ConfigureAwait(false);
        return rows.ConvertAll(static row => new Claim(row.ClaimType ?? "", row.ClaimValue ?? ""));
    }

    public Task AddClaimsAsync(TUser user, IEnumerable<Claim> claims, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(claims);
        foreach (var claim in claims)
            _writes.Hold(user, new SqlStatement(
                $"INSERT INTO {tables.UserClaims} (user_id, claim_type, claim_value) VALUES ({user.Id}, {claim.Type}, {claim.Value})"));

        return Task.CompletedTask;
    }

    public Task ReplaceClaimAsync(TUser user, Claim claim, Claim newClaim, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(newClaim);
        _writes.Hold(user, new SqlStatement(
            $"""
             UPDATE {tables.UserClaims} SET claim_type = {newClaim.Type}, claim_value = {newClaim.Value}
             WHERE user_id = {user.Id} AND claim_type = {claim.Type} AND claim_value = {claim.Value}
             """));
        return Task.CompletedTask;
    }

    public Task RemoveClaimsAsync(TUser user, IEnumerable<Claim> claims, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(claims);
        foreach (var claim in claims)
            _writes.Hold(user, new SqlStatement(
                $"DELETE FROM {tables.UserClaims} WHERE user_id = {user.Id} AND claim_type = {claim.Type} AND claim_value = {claim.Value}"));

        return Task.CompletedTask;
    }

    public async Task<IList<TUser>> GetUsersForClaimAsync(Claim claim, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(claim);
        return await _db.QueryAsync<TUser>(
            $"""
             {TUser.Select} WHERE id IN (
                 SELECT user_id FROM {tables.UserClaims} WHERE claim_type = {claim.Type} AND claim_value = {claim.Value})
             ORDER BY normalized_user_name
             """, cancellationToken).ConfigureAwait(false);
    }

    // ---- External logins --------------------------------------------------------------------------

    public Task AddLoginAsync(TUser user, UserLoginInfo login, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(login);
        _writes.Hold(user, new SqlStatement(
            $"""
             INSERT INTO {tables.UserLogins} (login_provider, provider_key, provider_display_name, user_id)
             VALUES ({login.LoginProvider}, {login.ProviderKey}, {login.ProviderDisplayName}, {user.Id})
             """));
        return Task.CompletedTask;
    }

    public Task RemoveLoginAsync(TUser user, string loginProvider, string providerKey, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        _writes.Hold(user, new SqlStatement(
            $"""
             DELETE FROM {tables.UserLogins}
             WHERE login_provider = {loginProvider} AND provider_key = {providerKey} AND user_id = {user.Id}
             """));
        return Task.CompletedTask;
    }

    public async Task<IList<UserLoginInfo>> GetLoginsAsync(TUser user, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        var rows = await _db.QueryAsync<LoginRow>(
            $"""
             SELECT login_provider, provider_key, provider_display_name FROM {tables.UserLogins}
             WHERE user_id = {user.Id} ORDER BY login_provider, provider_key
             """, cancellationToken).ConfigureAwait(false);
        return rows.ConvertAll(static row => new UserLoginInfo(row.LoginProvider, row.ProviderKey, row.ProviderDisplayName));
    }

    public Task<TUser?> FindByLoginAsync(string loginProvider, string providerKey, CancellationToken cancellationToken) {
        return _db.QuerySingleOrDefaultAsync<TUser>(
            $"""
             {TUser.Select} WHERE id = (
                 SELECT user_id FROM {tables.UserLogins}
                 WHERE login_provider = {loginProvider} AND provider_key = {providerKey})
             """, cancellationToken);
    }

    // ---- Tokens, the authenticator key and the recovery codes ---------------------------------------

    public Task SetTokenAsync(TUser user, string loginProvider, string name, string? value, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        _writes.Hold(user, new SqlStatement(
            $"""
             INSERT INTO {tables.UserTokens} (user_id, login_provider, name, value)
             VALUES ({user.Id}, {loginProvider}, {name}, {value})
             ON CONFLICT (user_id, login_provider, name) DO UPDATE SET value = EXCLUDED.value
             """));
        return Task.CompletedTask;
    }

    public Task RemoveTokenAsync(TUser user, string loginProvider, string name, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        _writes.Hold(user, new SqlStatement(
            $"DELETE FROM {tables.UserTokens} WHERE user_id = {user.Id} AND login_provider = {loginProvider} AND name = {name}"));
        return Task.CompletedTask;
    }

    public Task<string?> GetTokenAsync(TUser user, string loginProvider, string name, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        return _db.QueryValueOrDefaultAsync<string>(
            $"SELECT value FROM {tables.UserTokens} WHERE user_id = {user.Id} AND login_provider = {loginProvider} AND name = {name}",
            cancellationToken);
    }

    public Task SetAuthenticatorKeyAsync(TUser user, string key, CancellationToken cancellationToken) {
        return SetTokenAsync(user, InternalLoginProvider, AuthenticatorKeyTokenName, key, cancellationToken);
    }

    public Task<string?> GetAuthenticatorKeyAsync(TUser user, CancellationToken cancellationToken) {
        return GetTokenAsync(user, InternalLoginProvider, AuthenticatorKeyTokenName, cancellationToken);
    }

    public Task ReplaceCodesAsync(TUser user, IEnumerable<string> recoveryCodes, CancellationToken cancellationToken) {
        return SetTokenAsync(user, InternalLoginProvider, RecoveryCodeTokenName, string.Join(";", recoveryCodes), cancellationToken);
    }

    // Two requests that redeem one code both read it here, and the update of the user lets only the first one through.
    public async Task<bool> RedeemCodeAsync(TUser user, string code, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(code);
        var codes = await CodesAsync(user, cancellationToken).ConfigureAwait(false);
        if (!codes.Contains(code, StringComparer.Ordinal)) return false;

        await ReplaceCodesAsync(user, codes.Where(stored => stored != code), cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<int> CountCodesAsync(TUser user, CancellationToken cancellationToken) {
        return (await CodesAsync(user, cancellationToken).ConfigureAwait(false)).Length;
    }

    private async Task<string[]> CodesAsync(TUser user, CancellationToken cancellationToken) {
        var stored = await GetTokenAsync(user, InternalLoginProvider, RecoveryCodeTokenName, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrEmpty(stored) ? [] : stored.Split(';');
    }

    // ---- Passkeys ---------------------------------------------------------------------------------

    public Task AddOrUpdatePasskeyAsync(TUser user, UserPasskeyInfo passkey, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(passkey);
        var data = JsonSerializer.Serialize(new IdentityPasskeyData {
            PublicKey = passkey.PublicKey,
            Name = passkey.Name,
            CreatedAt = passkey.CreatedAt,
            SignCount = passkey.SignCount,
            Transports = passkey.Transports,
            IsUserVerified = passkey.IsUserVerified,
            IsBackupEligible = passkey.IsBackupEligible,
            IsBackedUp = passkey.IsBackedUp,
            AttestationObject = passkey.AttestationObject,
            ClientDataJson = passkey.ClientDataJson,
            Aaguid = passkey.Aaguid
        }, PasskeyJsonContext.Default.IdentityPasskeyData);
        // A credential belongs to the user that registered it: it never moves to another.
        _writes.Hold(user, new SqlStatement(
            $"""
             INSERT INTO {tables.UserPasskeys} AS stored (credential_id, user_id, data)
             VALUES ({passkey.CredentialId}, {user.Id}, {data}::jsonb)
             ON CONFLICT (credential_id) DO UPDATE SET data = EXCLUDED.data WHERE stored.user_id = EXCLUDED.user_id
             """), "The passkey is registered for another user.");
        return Task.CompletedTask;
    }

    public async Task<IList<UserPasskeyInfo>> GetPasskeysAsync(TUser user, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        var rows = await _db.QueryAsync<PasskeyRow>(
                $"SELECT credential_id, data::text AS data FROM {tables.UserPasskeys} WHERE user_id = {user.Id} ORDER BY credential_id",
                cancellationToken)
            .ConfigureAwait(false);
        return rows.ConvertAll(ToPasskey);
    }

    public Task<TUser?> FindByPasskeyIdAsync(byte[] credentialId, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(credentialId);
        return _db.QuerySingleOrDefaultAsync<TUser>(
            $"{TUser.Select} WHERE id = (SELECT user_id FROM {tables.UserPasskeys} WHERE credential_id = {credentialId})",
            cancellationToken);
    }

    public async Task<UserPasskeyInfo?> FindPasskeyAsync(TUser user, byte[] credentialId, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(credentialId);
        var row = await _db.QuerySingleOrDefaultAsync<PasskeyRow>(
            $"""
             SELECT credential_id, data::text AS data FROM {tables.UserPasskeys}
             WHERE credential_id = {credentialId} AND user_id = {user.Id}
             """, cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToPasskey(row);
    }

    public Task RemovePasskeyAsync(TUser user, byte[] credentialId, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(credentialId);
        _writes.Hold(user, new SqlStatement(
            $"DELETE FROM {tables.UserPasskeys} WHERE credential_id = {credentialId} AND user_id = {user.Id}"));
        return Task.CompletedTask;
    }

    private static UserPasskeyInfo ToPasskey(PasskeyRow row) {
        var data = JsonSerializer.Deserialize(row.Data, PasskeyJsonContext.Default.IdentityPasskeyData)
                   ?? throw new InvalidOperationException("A passkey's data column holds JSON null.");
        return new UserPasskeyInfo(row.CredentialId, data.PublicKey, data.CreatedAt, data.SignCount, data.Transports,
            data.IsUserVerified, data.IsBackupEligible, data.IsBackedUp, data.AttestationObject, data.ClientDataJson) {
            Name = data.Name,
            Aaguid = data.Aaguid
        };
    }

    // ---- The user's own properties: changed on the instance, written by the update -------------------

    public Task<string> GetUserIdAsync(TUser user, CancellationToken cancellationToken) {
        return Task.FromResult(IdentityKeys.Format(user.Id)!);
    }

    public Task<string?> GetUserNameAsync(TUser user, CancellationToken cancellationToken) {
        return Task.FromResult(user.UserName);
    }

    public Task SetUserNameAsync(TUser user, string? userName, CancellationToken cancellationToken) {
        user.UserName = userName;
        return Task.CompletedTask;
    }

    public Task<string?> GetNormalizedUserNameAsync(TUser user, CancellationToken cancellationToken) {
        return Task.FromResult(user.NormalizedUserName);
    }

    public Task SetNormalizedUserNameAsync(TUser user, string? normalizedName, CancellationToken cancellationToken) {
        user.NormalizedUserName = normalizedName;
        return Task.CompletedTask;
    }

    public Task SetPasswordHashAsync(TUser user, string? passwordHash, CancellationToken cancellationToken) {
        user.PasswordHash = passwordHash;
        return Task.CompletedTask;
    }

    public Task<string?> GetPasswordHashAsync(TUser user, CancellationToken cancellationToken) {
        return Task.FromResult(user.PasswordHash);
    }

    public Task<bool> HasPasswordAsync(TUser user, CancellationToken cancellationToken) {
        return Task.FromResult(user.PasswordHash is not null);
    }

    public Task SetSecurityStampAsync(TUser user, string stamp, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(stamp);
        user.SecurityStamp = stamp;
        return Task.CompletedTask;
    }

    public Task<string?> GetSecurityStampAsync(TUser user, CancellationToken cancellationToken) {
        return Task.FromResult(user.SecurityStamp);
    }

    public Task SetEmailAsync(TUser user, string? email, CancellationToken cancellationToken) {
        user.Email = email;
        return Task.CompletedTask;
    }

    public Task<string?> GetEmailAsync(TUser user, CancellationToken cancellationToken) {
        return Task.FromResult(user.Email);
    }

    public Task<bool> GetEmailConfirmedAsync(TUser user, CancellationToken cancellationToken) {
        return Task.FromResult(user.EmailConfirmed);
    }

    public Task SetEmailConfirmedAsync(TUser user, bool confirmed, CancellationToken cancellationToken) {
        user.EmailConfirmed = confirmed;
        return Task.CompletedTask;
    }

    public Task<string?> GetNormalizedEmailAsync(TUser user, CancellationToken cancellationToken) {
        return Task.FromResult(user.NormalizedEmail);
    }

    public Task SetNormalizedEmailAsync(TUser user, string? normalizedEmail, CancellationToken cancellationToken) {
        user.NormalizedEmail = normalizedEmail;
        return Task.CompletedTask;
    }

    public Task SetPhoneNumberAsync(TUser user, string? phoneNumber, CancellationToken cancellationToken) {
        user.PhoneNumber = phoneNumber;
        return Task.CompletedTask;
    }

    public Task<string?> GetPhoneNumberAsync(TUser user, CancellationToken cancellationToken) {
        return Task.FromResult(user.PhoneNumber);
    }

    public Task<bool> GetPhoneNumberConfirmedAsync(TUser user, CancellationToken cancellationToken) {
        return Task.FromResult(user.PhoneNumberConfirmed);
    }

    public Task SetPhoneNumberConfirmedAsync(TUser user, bool confirmed, CancellationToken cancellationToken) {
        user.PhoneNumberConfirmed = confirmed;
        return Task.CompletedTask;
    }

    public Task SetTwoFactorEnabledAsync(TUser user, bool enabled, CancellationToken cancellationToken) {
        user.TwoFactorEnabled = enabled;
        return Task.CompletedTask;
    }

    public Task<bool> GetTwoFactorEnabledAsync(TUser user, CancellationToken cancellationToken) {
        return Task.FromResult(user.TwoFactorEnabled);
    }

    public Task<DateTimeOffset?> GetLockoutEndDateAsync(TUser user, CancellationToken cancellationToken) {
        return Task.FromResult(user.LockoutEnd);
    }

    public Task SetLockoutEndDateAsync(TUser user, DateTimeOffset? lockoutEnd, CancellationToken cancellationToken) {
        user.LockoutEnd = lockoutEnd;
        return Task.CompletedTask;
    }

    public Task<int> IncrementAccessFailedCountAsync(TUser user, CancellationToken cancellationToken) {
        user.AccessFailedCount++;
        return Task.FromResult(user.AccessFailedCount);
    }

    public Task ResetAccessFailedCountAsync(TUser user, CancellationToken cancellationToken) {
        user.AccessFailedCount = 0;
        return Task.CompletedTask;
    }

    public Task<int> GetAccessFailedCountAsync(TUser user, CancellationToken cancellationToken) {
        return Task.FromResult(user.AccessFailedCount);
    }

    public Task<bool> GetLockoutEnabledAsync(TUser user, CancellationToken cancellationToken) {
        return Task.FromResult(user.LockoutEnabled);
    }

    public Task SetLockoutEnabledAsync(TUser user, bool enabled, CancellationToken cancellationToken) {
        user.LockoutEnabled = enabled;
        return Task.CompletedTask;
    }

    /// <summary>Nothing to dispose: the scope owns the session.</summary>
    public void Dispose() {
    }
}

/// <summary>The ids and stamps of both stores.</summary>
internal static class IdentityKeys {
    /// <summary>
    /// Gives a new row its id where Identity left it to the store: a Guid, and the text of one for a string key. A number
    /// is the database's.
    /// </summary>
    public static void Assign<TKey>(TKey? current, Action<TKey> set) {
        if (!EqualityComparer<TKey?>.Default.Equals(current, default)) return;

        if (typeof(TKey) == typeof(Guid)) set((TKey)(object)Guid.CreateVersion7());
        else if (typeof(TKey) == typeof(string)) set((TKey)(object)Guid.CreateVersion7().ToString());
    }

    /// <summary>The id as <c>ICurrentUser.UserId</c> has it, or <see langword="null"/> before the row has one.</summary>
    public static string? Format<TKey>(TKey? id) {
        return EqualityComparer<TKey?>.Default.Equals(id, default) ? null : Convert.ToString(id, CultureInfo.InvariantCulture);
    }

    /// <summary>A new concurrency stamp.</summary>
    public static string NewStamp() {
        return Guid.CreateVersion7().ToString();
    }
}
