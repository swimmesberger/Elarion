using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Protection;
using Elarion.Devices;
using Elarion.Devices.PostgreSql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Protection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>
/// The device identity stores, written once against the SQL session (ADR-0145), on real PostgreSQL in both hosts they
/// must work in unchanged. The tables come from the stores' migration stream.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlDeviceIdentityIntegrationTests(PostgreSqlDeviceIdentityFixture fixture)
    : IClassFixture<PostgreSqlDeviceIdentityFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task KeyStore_CreateGetRemove_Roundtrips(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IDeviceKeyStore>();
        var deviceId = NewDeviceId();
        var key = new byte[] { 1, 2, 3, 4, 5 };

        await store.PutAsync(deviceId, key, Ct);

        var stored = await store.GetKeyAsync(deviceId, Ct);
        stored.Should().NotBeNull();
        stored!.Value.ToArray().Should().Equal(key);

        (await store.RemoveAsync(deviceId, Ct)).Should().BeTrue();
        (await store.GetKeyAsync(deviceId, Ct)).Should().BeNull();
        (await store.RemoveAsync(deviceId, Ct)).Should().BeFalse();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task KeyStore_PutForAnExistingDevice_RotatesTheKey(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IDeviceKeyStore>();
        var deviceId = NewDeviceId();
        await store.PutAsync(deviceId, new byte[] { 1 }, Ct);

        await store.PutAsync(deviceId, new byte[] { 2 }, Ct);

        (await store.GetKeyAsync(deviceId, Ct))!.Value.ToArray().Should().Equal(2);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task KeyStore_AKeyWrittenInARolledBackUnitOfWork_IsKept(StoreHost kind) {
        // The stores work on a session of their own: provisioning a device is not part of the request's business
        // transaction, as it was not with the EF Core stores' scope of their own.
        var host = await fixture.GetHostAsync(kind);
        var deviceId = NewDeviceId();
        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<IDeviceKeyStore>().PutAsync(deviceId, new byte[] { 7 }, Ct);
            await unitOfWork.RollbackAsync(Ct);
        }

        (await host.Services.GetRequiredService<IDeviceKeyStore>().GetKeyAsync(deviceId, Ct)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task PairingStore_DuplicateHash_ReturnsFalseAndKeepsTheCurrentCode(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IPairingCodeStore>();
        var entry = NewEntry(TimeSpan.FromMinutes(5));

        (await store.TryReplaceAsync(entry, Ct)).Should().BeTrue();
        (await store.TryReplaceAsync(entry with { DeviceId = NewDeviceId() }, Ct)).Should().BeFalse();

        (await store.ClaimAsync(entry.CodeHash, DateTimeOffset.UtcNow, Ct))!.DeviceId.Should().Be(entry.DeviceId);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task PairingStore_Reissue_SupersedesTheDevicesOlderCodes(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IPairingCodeStore>();
        var first = NewEntry(TimeSpan.FromMinutes(5));
        var second = NewEntry(TimeSpan.FromMinutes(5)) with { DeviceId = first.DeviceId };
        await store.TryReplaceAsync(first, Ct);

        (await store.TryReplaceAsync(second, Ct)).Should().BeTrue();

        (await store.ClaimAsync(first.CodeHash, DateTimeOffset.UtcNow, Ct)).Should().BeNull();
        (await store.ClaimAsync(second.CodeHash, DateTimeOffset.UtcNow, Ct)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task PairingStore_ConcurrentReissuesForOneDevice_LeaveOneCode(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var nodeA = fixture.CreatePeer(host);
        await using var nodeB = fixture.CreatePeer(host);
        var deviceId = NewDeviceId();

        await Task.WhenAll(Enumerable.Range(0, 10).Select(index => {
            var node = index % 2 == 0 ? nodeA : nodeB;
            var entry = NewEntry(TimeSpan.FromMinutes(5)) with { DeviceId = deviceId };
            return node.Services.GetRequiredService<IPairingCodeStore>().TryReplaceAsync(entry, Ct).AsTask();
        }));

        (await host.ScalarAsync<long>(
                "SELECT count(*) FROM elarion_device_pairing_codes WHERE device_id = $1", deviceId))
            .Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task PairingStore_Revoke_RemovesEveryCodeOfTheDevice(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IPairingCodeStore>();
        var entry = NewEntry(TimeSpan.FromMinutes(5));
        await store.TryReplaceAsync(entry, Ct);

        (await store.RevokeAsync(entry.DeviceId, Ct)).Should().Be(1);
        (await store.RevokeAsync(entry.DeviceId, Ct)).Should().Be(0);
        (await store.ClaimAsync(entry.CodeHash, DateTimeOffset.UtcNow, Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task PairingStore_Claim_ConsumesExactlyOnce(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IPairingCodeStore>();
        var entry = NewEntry(TimeSpan.FromMinutes(5));
        await store.TryReplaceAsync(entry, Ct);

        var claimed = await store.ClaimAsync(entry.CodeHash, DateTimeOffset.UtcNow, Ct);
        claimed.Should().NotBeNull();
        claimed!.CodeHash.Should().Be(entry.CodeHash);
        claimed.DeviceId.Should().Be(entry.DeviceId);
        claimed.ExpiresAt.Should().BeCloseTo(entry.ExpiresAt, TimeSpan.FromMilliseconds(1));

        (await store.ClaimAsync(entry.CodeHash, DateTimeOffset.UtcNow, Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task PairingStore_ConcurrentClaims_HaveExactlyOneWinner(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var nodeA = fixture.CreatePeer(host);
        await using var nodeB = fixture.CreatePeer(host);
        var entry = NewEntry(TimeSpan.FromMinutes(5));
        await nodeA.Services.GetRequiredService<IPairingCodeStore>().TryReplaceAsync(entry, Ct);

        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(index =>
            (index % 2 == 0 ? nodeA : nodeB).Services.GetRequiredService<IPairingCodeStore>()
            .ClaimAsync(entry.CodeHash, DateTimeOffset.UtcNow, Ct).AsTask()));

        claims.Count(claimedEntry => claimedEntry is not null).Should().Be(1);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task PairingStore_ExpiredEntry_NeverClaims(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IPairingCodeStore>();
        var entry = NewEntry(TimeSpan.FromMinutes(-1));
        await store.TryReplaceAsync(entry, Ct);

        (await store.ClaimAsync(entry.CodeHash, DateTimeOffset.UtcNow, Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task PairingStore_DeleteExpired_RemovesOnlyExpiredRows(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var store = host.Services.GetRequiredService<IPairingCodeStore>();
        var expired = NewEntry(TimeSpan.FromMinutes(-1));
        var live = NewEntry(TimeSpan.FromMinutes(5));
        await store.TryReplaceAsync(expired, Ct);
        await store.TryReplaceAsync(live, Ct);

        var removed = await store.DeleteExpiredAsync(DateTimeOffset.UtcNow, Ct);

        removed.Should().BeGreaterThanOrEqualTo(1);
        (await store.ClaimAsync(expired.CodeHash, DateTimeOffset.UtcNow.AddHours(-1), Ct)).Should().BeNull();
        (await store.ClaimAsync(live.CodeHash, DateTimeOffset.UtcNow, Ct))!.DeviceId.Should().Be(live.DeviceId);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task FullChain_IssueRedeemVerify_OverTheDurableStores(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        var pairing = host.Services.GetRequiredService<IDevicePairingService>();
        var verifier = host.Services.GetRequiredService<HmacChallengeVerifier>();

        var issued = await pairing.IssueAsync(cancellationToken: Ct);
        var credentials = await pairing.RedeemAsync(issued.Code, Ct);
        credentials.Should().NotBeNull();

        var nonce = HmacChallengeVerifier.CreateNonce();
        var response = HmacChallengeVerifier.ComputeResponse(credentials!.Key.Span, nonce);
        var principal = await verifier.VerifyAsync(credentials.DeviceId, nonce, response, Ct);

        principal.Should().NotBeNull();
        DevicePrincipal.GetDeviceId(principal!).Should().Be(issued.DeviceId);

        (await pairing.RedeemAsync(issued.Code, Ct)).Should().BeNull();
    }

    [Fact]
    public async Task TheTables_HaveThePublishedNamesKeysAndIndexes() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);

        var keyColumns = await host.ScalarAsync<string>(
            "SELECT string_agg(column_name, ',' ORDER BY column_name) FROM information_schema.columns "
            + "WHERE table_name = 'elarion_device_keys'");
        var codeColumns = await host.ScalarAsync<string>(
            "SELECT string_agg(column_name, ',' ORDER BY column_name) FROM information_schema.columns "
            + "WHERE table_name = 'elarion_device_pairing_codes'");
        var indexes = await host.ScalarAsync<string>(
            "SELECT string_agg(indexname, ',' ORDER BY indexname) FROM pg_indexes "
            + "WHERE tablename IN ('elarion_device_keys', 'elarion_device_pairing_codes')");
        var deviceIdLength = await host.ScalarAsync<int>(
            "SELECT character_maximum_length FROM information_schema.columns "
            + "WHERE table_name = 'elarion_device_keys' AND column_name = 'device_id'");

        keyColumns.Should().Be("created_on_utc,device_id,key,protected_key");
        codeColumns.Should().Be("code_hash,created_on_utc,device_id,expires_on_utc");
        indexes.Should().Be(
            "IX_elarion_device_pairing_codes_device_id,IX_elarion_device_pairing_codes_expires_on_utc,"
            + "PK_elarion_device_keys,PK_elarion_device_pairing_codes");
        deviceIdLength.Should().Be(DeviceIds.MaxLength);
    }

    private static string NewDeviceId() {
        return Guid.CreateVersion7().ToString();
    }

    private static PairingCodeEntry NewEntry(TimeSpan expiresIn) {
        return new PairingCodeEntry {
            CodeHash = Convert.ToHexStringLower(Guid.CreateVersion7().ToByteArray()),
            DeviceId = NewDeviceId(),
            ExpiresAt = DateTimeOffset.UtcNow + expiresIn
        };
    }
}

/// <summary>The device identity stores on the shared store fixture: their tables created by the stores' migration stream.</summary>
public sealed class PostgreSqlDeviceIdentityFixture : PostgreSqlStoreFixture {
    // One key ring for every host of the fixture, as the nodes of one deployment share it.
    private readonly IColumnProtector _protector = ProtectionTestKeys.Ephemeral();

    protected override void AddStore(IServiceCollection services) {
        services.AddElarionPostgreSqlDeviceIdentity();
        services.AddSingleton(_protector);
    }
}
