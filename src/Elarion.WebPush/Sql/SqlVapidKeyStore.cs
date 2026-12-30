using Elarion.Settings;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.WebPush.Sql;

/// <summary>
/// The durable <see cref="IVapidKeyStore"/>, written once against the SQL session (ADR-0145), on the catalog session:
/// the key pair is the application's, so on a store per tenant it is in the catalog (ADR-0160).
/// </summary>
/// <remarks>
/// <para>
/// The first-use race is settled by the primary key: every node inserts its candidate with
/// <c>ON CONFLICT DO NOTHING</c> and then reads the row back, so all of them adopt the single winner.
/// </para>
/// <para>
/// The private key is protected at rest through the framework's protection seam, the registered
/// <see cref="ISettingValueProtector"/> (ADR-0078; <c>AddElarionSettingsDataProtection()</c> is the shipped
/// implementation), bound to the key pair's public half so a payload copied onto another row does not decrypt. The
/// store fails closed: without a protector it cannot be constructed, and a payload that does not decrypt throws
/// <see cref="SettingProtectionException"/> instead of generating a replacement pair (which would invalidate every
/// subscription). A legacy row written before protection existed (no protection scheme) is accepted once and
/// re-protected in place, as is a payload under a retired key.
/// </para>
/// <para>
/// Unlike the subscription store, a singleton on a session of its own, deliberately outside any caller's unit of
/// work: the provider caches the pair for the life of the process, so it must be stored for good before it is used — a
/// caller's rollback must never un-store a key that browsers already subscribed against. To keep that first write away
/// from callers entirely (on SQLite it would wait for a caller's write lock), the pair is resolved when the host
/// starts; see <c>AddElarionSqlWebPush</c>.
/// </para>
/// </remarks>
internal sealed class SqlVapidKeyStore : IVapidKeyStore {
    /// <summary>The root of the purpose string the private key is protected under.</summary>
    public const string PurposePrefix = "Elarion.WebPush.VapidKey";

    private readonly ISettingValueProtector _protector;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates the store.</summary>
    /// <param name="scopeFactory">Opens the store's own scope, and so its own session, per operation.</param>
    /// <param name="timeProvider">The clock stamping a newly stored pair.</param>
    /// <param name="protector">The at-rest protector for the private key; required (there is no unprotected fallback).</param>
    /// <exception cref="SettingProtectionException">No <see cref="ISettingValueProtector"/> is registered.</exception>
    public SqlVapidKeyStore(
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ISettingValueProtector? protector = null) {
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _protector = protector ?? throw new SettingProtectionException(
            "The Web Push VAPID private key is protected at rest, but no ISettingValueProtector is registered. "
            + "Call AddElarionSettingsDataProtection() (Elarion.Settings.DataProtection) or register your own "
            + "protector, or configure WebPushOptions.PublicKey/PrivateKey from a secret store.");
    }

    /// <inheritdoc />
    public async ValueTask<VapidKeys?> GetAsync(CancellationToken cancellationToken = default) {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlOwnStoreSession>();
        return await ReadAsync(session, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<VapidKeys> GetOrAddAsync(VapidKeys candidate, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(candidate);
        await using var scope = _scopeFactory.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlOwnStoreSession>();
        await InsertAsync(session, candidate.PublicKey, Protect(candidate), cancellationToken).ConfigureAwait(false);
        return await ReadAsync(session, cancellationToken).ConfigureAwait(false)
               ?? throw new InvalidOperationException("The VAPID key row vanished right after it was inserted.");
    }

    /// <inheritdoc />
    /// <remarks>
    /// The private key is protected with the same purpose as a generated pair, so an imported pair is
    /// indistinguishable from one the store minted. Atomicity rests on the primary key: the insert is
    /// <c>ON CONFLICT DO NOTHING</c> and the stored row is read back, so concurrent imports of different pairs leave
    /// one winner and refuse the rest. An overwrite is an explicit, last-writer-wins replacement.
    /// </remarks>
    public async ValueTask<VapidKeyImportResult> ImportAsync(
        VapidKeys keys, bool overwrite = false, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(keys);
        keys.Validate();
        await using var scope = _scopeFactory.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlOwnStoreSession>();
        var payload = Protect(keys);
        while (true) {
            if (await InsertAsync(session, keys.PublicKey, payload, cancellationToken).ConfigureAwait(false))
                return VapidKeyImportResult.Imported;

            var stored = await ReadAsync(session, cancellationToken).ConfigureAwait(false);
            // The row vanished between the conflict and the read (a manual delete): insert it afresh.
            if (stored is null) continue;

            if (Same(stored, keys)) return VapidKeyImportResult.Unchanged;

            if (!overwrite) return VapidKeyImportResult.Refused;

            var replaced = await session.ExecuteAsync(
                    $"""
                     UPDATE elarion_vapid_keys
                     SET public_key = {keys.PublicKey}, private_key = {payload}, protection = {_protector.Scheme},
                         created_on_utc = {_timeProvider.GetUtcNow().ToUniversalTime()}
                     WHERE name = {VapidKeyRow.DefaultName}
                     """, cancellationToken)
                .ConfigureAwait(false);
            // The row vanished between the conflict and the update (a manual delete): insert it afresh.
            if (replaced > 0) return VapidKeyImportResult.Replaced;
        }
    }

    private static string Purpose(string publicKey) {
        return $"{PurposePrefix}/{VapidKeyRow.DefaultName}/{publicKey}";
    }

    private static bool Same(VapidKeys left, VapidKeys right) {
        return string.Equals(left.PublicKey, right.PublicKey, StringComparison.Ordinal)
               && string.Equals(left.PrivateKey, right.PrivateKey, StringComparison.Ordinal);
    }

    private string Protect(VapidKeys keys) {
        return _protector.Protect(Purpose(keys.PublicKey), keys.PrivateKey);
    }

    // DO NOTHING: when another node won the first insert, the loser reads the winner back.
    private async Task<bool> InsertAsync(ISqlStatementSession session, string publicKey, string protectedPrivateKey,
        CancellationToken cancellationToken) {
        var inserted = await session.ExecuteAsync(
                $"""
                 INSERT INTO elarion_vapid_keys (name, public_key, private_key, protection, created_on_utc)
                 VALUES ({VapidKeyRow.DefaultName}, {publicKey}, {protectedPrivateKey}, {_protector.Scheme},
                         {_timeProvider.GetUtcNow().ToUniversalTime()})
                 ON CONFLICT (name) DO NOTHING
                 """, cancellationToken)
            .ConfigureAwait(false);
        return inserted > 0;
    }

    private async Task<VapidKeys?> ReadAsync(ISqlStatementSession session, CancellationToken cancellationToken) {
        var row = await session.FindAsync(VapidKeyRow.ByKey(VapidKeyRow.DefaultName), cancellationToken)
            .ConfigureAwait(false);
        if (row is null) return null;

        if (row.Protection is null) {
            // A row from before protection existed: plaintext, accepted once and protected in place.
            await RewriteAsync(session, row, row.PrivateKey, cancellationToken).ConfigureAwait(false);
            return new VapidKeys { PublicKey = row.PublicKey, PrivateKey = row.PrivateKey };
        }

        if (!string.Equals(row.Protection, _protector.Scheme, StringComparison.Ordinal))
            throw new SettingProtectionException(
                $"The stored VAPID private key was protected with scheme '{row.Protection}', but the registered "
                + $"protector's scheme is '{_protector.Scheme}'.");

        var unprotected = _protector.Unprotect(Purpose(row.PublicKey), row.PrivateKey);
        if (unprotected.RequiresReprotection)
            await RewriteAsync(session, row, unprotected.Plaintext, cancellationToken).ConfigureAwait(false);
        return new VapidKeys { PublicKey = row.PublicKey, PrivateKey = unprotected.Plaintext };
    }

    // Guarded by the exact stored value, so a concurrent writer (another node re-protecting the same row) wins.
    private async Task RewriteAsync(ISqlStatementSession session, VapidKeyRow stored, string plaintext,
        CancellationToken cancellationToken) {
        var payload = _protector.Protect(Purpose(stored.PublicKey), plaintext);
        var scheme = _protector.Scheme;
        // A null is compared with IS NULL: "protection = NULL" matches nothing.
        var guard = stored.Protection is null
            ? SqlStatement.Verbatim("protection IS NULL")
            : new SqlStatement($"protection = {stored.Protection}");
        await session.ExecuteAsync(
                $"""
                 UPDATE elarion_vapid_keys SET private_key = {payload}, protection = {scheme}
                 WHERE name = {VapidKeyRow.DefaultName} AND private_key = {stored.PrivateKey} AND {guard}
                 """, cancellationToken)
            .ConfigureAwait(false);
    }
}
