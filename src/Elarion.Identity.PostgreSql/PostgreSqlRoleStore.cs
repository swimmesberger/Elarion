using System.Globalization;
using System.Security.Claims;
using Elarion.Sql;
using Microsoft.AspNetCore.Identity;

namespace Elarion.Identity.PostgreSql;

/// <summary>
/// The role store of ASP.NET Core Identity on the SQL session (ADR-0288), beside
/// <see cref="PostgreSqlUserStore{TUser, TRole, TKey}"/> and by the same rules: no LINQ, so <c>RoleManager.Roles</c> is not
/// supported, and a claim is written with the role's next update, which <c>RoleManager</c> always sends.
/// </summary>
internal sealed class PostgreSqlRoleStore<TRole, TKey>(
    IdentitySession identitySession,
    IdentityTables tables,
    IdentityRowUpdate<TRole> update,
    IdentityErrorDescriber? describer = null) : IRoleClaimStore<TRole>
    where TRole : IdentityRole<TKey>, ISqlRecord<TRole>
    where TKey : IEquatable<TKey>, IParsable<TKey> {
    private readonly ISqlStatementSession _db = identitySession.Session;
    private readonly IdentityWrites<TRole> _writes = new(identitySession.Session, update, tables.RoleNameIndex);
    private readonly IdentityErrorDescriber _describer = describer ?? new IdentityErrorDescriber();

    public async Task<IdentityResult> CreateAsync(TRole role, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(role);
        IdentityKeys.Assign<TKey>(role.Id, id => role.Id = id);
        // Identity gives a new user a stamp and a new role none; with one, a second writer is told from the first.
        role.ConcurrencyStamp ??= IdentityKeys.NewStamp();
        var (outcome, stored) = await _writes.InsertAsync(role, cancellationToken).ConfigureAwait(false);
        role.Id = stored.Id;
        return Result(outcome, role);
    }

    public async Task<IdentityResult> UpdateAsync(TRole role, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(role);
        var previous = role.ConcurrencyStamp;
        role.ConcurrencyStamp = IdentityKeys.NewStamp();
        var outcome = IdentityWriteOutcome.Stale;
        try {
            outcome = await _writes.UpdateAsync(role, previous, cancellationToken).ConfigureAwait(false);
        }
        finally {
            if (outcome is not IdentityWriteOutcome.Written) role.ConcurrencyStamp = previous;
        }

        return Result(outcome, role);
    }

    public async Task<IdentityResult> DeleteAsync(TRole role, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(role);
        return Result(
            await _writes.DeleteAsync(role, role.Id, role.ConcurrencyStamp, cancellationToken).ConfigureAwait(false), role);
    }

    public async Task<TRole?> FindByIdAsync(string roleId, CancellationToken cancellationToken) {
        if (!TKey.TryParse(roleId, CultureInfo.InvariantCulture, out var id)) return null;

        return await _db.QuerySingleOrDefaultAsync<TRole>($"{TRole.Select} WHERE id = {id}", cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<TRole?> FindByNameAsync(string normalizedRoleName, CancellationToken cancellationToken) {
        return _db.QuerySingleOrDefaultAsync<TRole>(
            $"{TRole.Select} WHERE normalized_name = {normalizedRoleName}", cancellationToken);
    }

    public async Task<IList<Claim>> GetClaimsAsync(TRole role, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(role);
        var rows = await _db.QueryAsync<ClaimRow>(
                $"SELECT claim_type, claim_value FROM {tables.RoleClaims} WHERE role_id = {role.Id} ORDER BY id", cancellationToken)
            .ConfigureAwait(false);
        return rows.ConvertAll(static row => new Claim(row.ClaimType ?? "", row.ClaimValue ?? ""));
    }

    public Task AddClaimAsync(TRole role, Claim claim, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(claim);
        _writes.Hold(role, new SqlStatement(
            $"INSERT INTO {tables.RoleClaims} (role_id, claim_type, claim_value) VALUES ({role.Id}, {claim.Type}, {claim.Value})"));
        return Task.CompletedTask;
    }

    public Task RemoveClaimAsync(TRole role, Claim claim, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(claim);
        _writes.Hold(role, new SqlStatement(
            $"DELETE FROM {tables.RoleClaims} WHERE role_id = {role.Id} AND claim_type = {claim.Type} AND claim_value = {claim.Value}"));
        return Task.CompletedTask;
    }

    public Task<string> GetRoleIdAsync(TRole role, CancellationToken cancellationToken) {
        return Task.FromResult(IdentityKeys.Format(role.Id)!);
    }

    public Task<string?> GetRoleNameAsync(TRole role, CancellationToken cancellationToken) {
        return Task.FromResult(role.Name);
    }

    public Task SetRoleNameAsync(TRole role, string? roleName, CancellationToken cancellationToken) {
        role.Name = roleName;
        return Task.CompletedTask;
    }

    public Task<string?> GetNormalizedRoleNameAsync(TRole role, CancellationToken cancellationToken) {
        return Task.FromResult(role.NormalizedName);
    }

    public Task SetNormalizedRoleNameAsync(TRole role, string? normalizedName, CancellationToken cancellationToken) {
        role.NormalizedName = normalizedName;
        return Task.CompletedTask;
    }

    private IdentityResult Result(IdentityWriteOutcome outcome, TRole role) {
        return outcome switch {
            IdentityWriteOutcome.Written => IdentityResult.Success,
            IdentityWriteOutcome.NameTaken => IdentityResult.Failed(_describer.DuplicateRoleName(role.Name ?? "")),
            _ => IdentityResult.Failed(_describer.ConcurrencyFailure())
        };
    }

    /// <summary>Nothing to dispose: the scope owns the session.</summary>
    public void Dispose() {
    }
}
