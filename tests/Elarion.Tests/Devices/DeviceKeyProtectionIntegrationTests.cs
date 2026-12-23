using System.Collections.Concurrent;
using System.Security.Cryptography;
using AwesomeAssertions;
using Elarion.Abstractions.Protection;
using Elarion.Devices;
using Elarion.Devices.PostgreSql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Protection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>
/// Device keys encrypted at rest (spec 0101, ADR-0262), on real PostgreSQL in both hosts the stores work in. Each test has
/// a database of its own, because the start step works on the whole table.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DeviceKeyProtectionIntegrationTests(PostgreSqlDeviceIdentityFixture fixture)
    : IClassFixture<PostgreSqlDeviceIdentityFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task AStoredKey_IsNowhereInTheTable_AfterPairingAndAfterRotation(StoreHost kind) {
        await using var host = await fixture.CreateHostAsync(kind);
        var pairing = host.Services.GetRequiredService<IDevicePairingService>();
        var first = await PairAsync(pairing, null);
        await AssertNotInTheClearAsync(host, first);

        var rotated = await PairAsync(pairing, first.DeviceId);

        await AssertNotInTheClearAsync(host, rotated);
        (await VerifiesAsync(host, rotated.DeviceId, rotated.Key.ToArray())).Should().BeTrue();
        (await VerifiesAsync(host, first.DeviceId, first.Key.ToArray())).Should().BeFalse();
    }

    [Fact]
    public async Task AValueCopiedToAnotherDevice_DoesNotOpen() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        var store = host.Services.GetRequiredService<IDeviceKeyStore>();
        await store.PutAsync("a", NewKey(), Ct);
        await store.PutAsync("b", NewKey(), Ct);
        await ExecuteAsync(host, """
            UPDATE elarion_device_keys SET protected_key =
                (SELECT protected_key FROM elarion_device_keys WHERE device_id = 'a') WHERE device_id = 'b'
            """);

        var read = async () => await store.GetKeyAsync("b", Ct);

        await read.Should().ThrowAsync<ColumnProtectionException>();
    }

    [Fact]
    public async Task TheHostsOwnProtector_IsTheOneUsed() {
        var protector = new HookedProtector(ProtectionTestKeys.Ephemeral()) { Scheme = "my-vault.v1" };
        await using var host = await HostAsync(StoreHost.Sql, protector);
        var store = host.Services.GetRequiredService<IDeviceKeyStore>();
        var key = NewKey();

        await store.PutAsync("a", key, Ct);

        (await host.ScalarAsync<string>("SELECT protected_key FROM elarion_device_keys")).Should().StartWith("my-vault.v1:");
        (await store.GetKeyAsync("a", Ct))!.Value.ToArray().Should().Equal(key);
    }

    [Fact]
    public async Task AnUnknownDevice_CostsTheDecryptionAKnownOneCosts() {
        var protector = new HookedProtector(ProtectionTestKeys.Ephemeral());
        await using var host = await HostAsync(StoreHost.Sql, protector);
        var store = host.Services.GetRequiredService<IDeviceKeyStore>();
        var known = Guid.CreateVersion7().ToString();
        await store.PutAsync(known, NewKey(), Ct);

        (await store.GetKeyAsync(known, Ct)).Should().NotBeNull();
        var (forKnown, purposeLength, valueLength) = (protector.Opened, protector.LastPurpose!.Length, protector.LastLength);
        (await store.GetKeyAsync(Guid.CreateVersion7().ToString(), Ct)).Should().BeNull();

        forKnown.Should().Be(1);
        protector.Opened.Should().Be(2);
        protector.LastPurpose!.Length.Should().Be(purposeLength);
        protector.LastLength.Should().Be(valueLength);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task KeysInTheClear_AreEncryptedAtStart_AndEveryDeviceStillSignsIn(StoreHost kind) {
        var logs = new CollectedLogs();
        await using var host = await HostAsync(kind, ProtectionTestKeys.Ephemeral(), logs);
        var keys = Enumerable.Range(0, 5).ToDictionary(static i => $"device-{i}", static _ => NewKey());
        foreach (var (id, key) in keys) await StoreAsTheOlderVersionAsync(host, id, key);

        await StartAsync(host);

        (await host.ScalarAsync<long>("SELECT count(*) FROM elarion_device_keys WHERE key IS NOT NULL")).Should().Be(0);
        foreach (var (id, key) in keys) {
            await AssertNotInTheClearAsync(host, new DeviceCredentials { DeviceId = id, Key = key });
            (await VerifiesAsync(host, id, key)).Should().BeTrue();
        }

        logs.Of(LogLevel.Warning).Should().ContainSingle()
            .Which.Should().StartWith("Encrypted 5 device keys").And.Contain("Backups taken before still contain them");

        await StartAsync(host);
        logs.Of(LogLevel.Warning).Should().ContainSingle("the second start finds nothing to do");
        logs.Of(LogLevel.Error).Should().BeEmpty();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task AKeyAnOlderNodeStoredLater_IsTheOneUsed_AndIsEncryptedWhenRead(StoreHost kind) {
        await using var host = await fixture.CreateHostAsync(kind);
        var store = host.Services.GetRequiredService<IDeviceKeyStore>();
        await store.PutAsync("rotated", NewKey(), Ct);
        byte[] rotated = NewKey(), added = NewKey();

        await StoreAsTheOlderVersionAsync(host, "rotated", rotated);
        await StoreAsTheOlderVersionAsync(host, "added", added);

        foreach (var (id, key) in new[] { ("rotated", rotated), ("added", added) }) {
            (await VerifiesAsync(host, id, key)).Should().BeTrue();
            await AssertNotInTheClearAsync(host, new DeviceCredentials { DeviceId = id, Key = key });
            (await VerifiesAsync(host, id, key)).Should().BeTrue();
        }
    }

    [Fact]
    public async Task AfterTheKeyRingIsRevoked_DevicesSignIn_AndTheirKeysMoveToTheNewKey() {
        using var ring = new ProtectionTestKeys();
        var key = NewKey();
        StoreTestHost host;
        await using (var before = ring.BuildProvider()) {
            host = await HostAsync(StoreHost.Sql, before.GetRequiredService<IColumnProtector>());
            await host.Services.GetRequiredService<IDeviceKeyStore>().PutAsync("a", key, Ct);
            var manager = before.GetRequiredService<IKeyManager>();
            manager.RevokeAllKeys(DateTimeOffset.UtcNow);
            var now = DateTimeOffset.UtcNow.AddSeconds(1);
            manager.CreateNewKey(now, now.AddDays(90));
        }

        await using var _ = host;
        await using var after = ring.BuildProvider();
        var protector = after.GetRequiredService<IColumnProtector>();
        await using var restarted = fixture.CreatePeer(host, services => services.AddSingleton(protector));
        protector.Unprotect("elarion.devices.key/a", await StoredAsync(host, "a")).RequiresReprotection.Should().BeTrue();

        await StartAsync(restarted);

        (await VerifiesAsync(restarted, "a", key)).Should().BeTrue();
        protector.Unprotect("elarion.devices.key/a", await StoredAsync(host, "a")).RequiresReprotection.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APairingWhileAKeyIsBeingEncrypted_Wins(bool atStart) {
        var inner = ProtectionTestKeys.Ephemeral();
        var protector = new HookedProtector(inner);
        await using var host = await HostAsync(StoreHost.Sql, protector);
        await using var other = fixture.CreatePeer(host, services => services.AddSingleton(inner));
        byte[] old = NewKey(), paired = NewKey();
        await StoreAsTheOlderVersionAsync(host, "a", old);
        // Runs after the row was read and before it is written.
        protector.BeforeProtect = () => Task.Run(async () =>
            await other.Services.GetRequiredService<IDeviceKeyStore>().PutAsync("a", paired, Ct), Ct).Wait(Ct);

        if (atStart) await StartAsync(host);
        else await host.Services.GetRequiredService<IDeviceKeyStore>().GetKeyAsync("a", Ct);

        (await VerifiesAsync(host, "a", paired)).Should().BeTrue();
        (await VerifiesAsync(host, "a", old)).Should().BeFalse();
    }

    [Fact]
    public async Task TwoNodesStartingAtOnce_ConvertEveryKeyOnce() {
        var protector = ProtectionTestKeys.Ephemeral();
        var logs = new CollectedLogs();
        await using var host = await HostAsync(StoreHost.Sql, protector, logs);
        await using var peer = fixture.CreatePeer(host, services => {
            services.AddSingleton(protector);
            services.AddSingleton<ILoggerProvider>(logs);
        });
        await InsertFleetAsync(host, 1200);

        await Task.WhenAll(StartAsync(host), StartAsync(peer));

        (await host.ScalarAsync<long>("SELECT count(*) FROM elarion_device_keys WHERE key IS NOT NULL")).Should().Be(0);
        logs.Of(LogLevel.Error).Should().BeEmpty();
        logs.Of(LogLevel.Warning).Sum(static line => int.Parse(line.Split(' ')[1])).Should().Be(1200);
    }

    [Fact]
    public async Task ADamagedKey_IsReported_LeftAlone_AndDoesNotStopTheOthers() {
        var logs = new CollectedLogs();
        await using var host = await HostAsync(StoreHost.Sql, ProtectionTestKeys.Ephemeral(), logs);
        var key = NewKey();
        await StoreAsTheOlderVersionAsync(host, "z", key);
        await ExecuteAsync(host, """
            INSERT INTO elarion_device_keys (device_id, protected_key, created_on_utc)
            VALUES ('a', 'no protected value', now()), ('b', 'aspnet-dp.v1:AAAA', now())
            """);

        await StartAsync(host);

        logs.Of(LogLevel.Error).Should().ContainSingle().Which.Should().StartWith("2 stored device keys do not open");
        (await host.ScalarAsync<string>("SELECT protected_key FROM elarion_device_keys WHERE device_id = 'a'"))
            .Should().Be("no protected value");
        (await VerifiesAsync(host, "z", key)).Should().BeTrue();
        await AssertNotInTheClearAsync(host, new DeviceCredentials { DeviceId = "z", Key = key });
    }

    [Fact]
    public async Task AnotherKeyRing_IsAnError_AndNotAnUnknownDevice() {
        var logs = new CollectedLogs();
        var right = ProtectionTestKeys.Ephemeral();
        await using var host = await HostAsync(StoreHost.Sql, right);
        var key = NewKey();
        await host.Services.GetRequiredService<IDeviceKeyStore>().PutAsync("a", key, Ct);
        var stored = (await StoredAsync(host, "a")).Stored;
        await using var wrong = fixture.CreatePeer(host, services => {
            services.AddSingleton(ProtectionTestKeys.Ephemeral());
            services.AddSingleton<ILoggerProvider>(logs);
        });

        await StartAsync(wrong);
        var verify = () => VerifiesAsync(wrong, "a", key);

        var message = (await verify.Should().ThrowAsync<ColumnProtectionException>()).Which.ToString();
        message.Should().NotContain(stored).And.NotContain(Convert.ToBase64String(key));
        logs.Of(LogLevel.Error).Should().ContainSingle().Which.Should().StartWith("1 stored device keys do not open");
        (await StoredAsync(host, "a")).Stored.Should().Be(stored);
        (await VerifiesAsync(host, "a", key)).Should().BeTrue();
    }

    [Fact]
    public async Task AFleetOfTenThousand_IsConvertedWithinTheTimeOfOneStart() {
        await using var host = await HostAsync(StoreHost.Sql, ProtectionTestKeys.Ephemeral());
        await InsertFleetAsync(host, 10_000);

        await StartAsync(host); // stops by itself after 30 seconds, and leaves the rest in the clear

        (await host.ScalarAsync<long>("SELECT count(*) FROM elarion_device_keys WHERE key IS NOT NULL")).Should().Be(0);
    }

    [Fact]
    public async Task WithoutTheTable_TheHostStarts_AndSaysSo() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var logs = new CollectedLogs();
        await using var host = new StoreTestHost(StoreHost.Sql, await fixture.CreateDatabaseAsync(Ct), services => {
            services.AddElarionPostgreSqlDeviceIdentity();
            services.AddSingleton(ProtectionTestKeys.Ephemeral());
            services.AddSingleton<ILoggerProvider>(logs);
        });

        await StartAsync(host);

        logs.Of(LogLevel.Error).Should().ContainSingle().Which.Should().Contain("did not finish");
    }

    private Task<StoreTestHost> HostAsync(StoreHost kind, IColumnProtector protector, CollectedLogs? logs = null) {
        return fixture.CreateHostAsync(kind, services => {
            services.AddSingleton(protector);
            if (logs is not null) services.AddSingleton<ILoggerProvider>(logs);
        });
    }

    private static Task StartAsync(StoreTestHost host) {
        return host.Services.GetServices<IHostedService>().OfType<DeviceKeyProtectionStart>().Single().StartAsync(Ct);
    }

    private static byte[] NewKey() {
        return RandomNumberGenerator.GetBytes(32);
    }

    private static async Task<DeviceCredentials> PairAsync(IDevicePairingService pairing, string? deviceId) {
        var code = await pairing.IssueAsync(new PairingCodeIssueOptions { DeviceId = deviceId }, Ct);
        return (await pairing.RedeemAsync(code.Code, Ct))!;
    }

    private static async Task<bool> VerifiesAsync(StoreTestHost host, string deviceId, byte[] key) {
        var nonce = HmacChallengeVerifier.CreateNonce();
        return await host.Services.GetRequiredService<HmacChallengeVerifier>()
            .VerifyAsync(deviceId, nonce, HmacChallengeVerifier.ComputeResponse(key, nonce), Ct) is not null;
    }

    // The statement of the version before ADR-0262, as a node that was not updated yet still sends it.
    private static Task StoreAsTheOlderVersionAsync(StoreTestHost host, string deviceId, byte[] key) {
        return ExecuteAsync(host, """
            INSERT INTO elarion_device_keys (device_id, key, created_on_utc)
            VALUES ($1, $2, now())
            ON CONFLICT (device_id) DO UPDATE SET key = EXCLUDED.key, created_on_utc = EXCLUDED.created_on_utc
            """, deviceId, key);
    }

    private static Task InsertFleetAsync(StoreTestHost host, int count) {
        return ExecuteAsync(host, """
            INSERT INTO elarion_device_keys (device_id, key, created_on_utc)
            SELECT 'device-' || n, sha256(n::text::bytea), now() FROM generate_series(1, $1) AS n
            """, count);
    }

    private static async Task<ProtectedValue> StoredAsync(StoreTestHost host, string deviceId) {
        return ProtectedValue.FromStored(await host.ScalarAsync<string>(
            "SELECT protected_key FROM elarion_device_keys WHERE device_id = $1", deviceId));
    }

    private static async Task AssertNotInTheClearAsync(StoreTestHost host, DeviceCredentials device) {
        // A bytea prints as hexadecimal, as it does in a dump.
        var row = await host.ScalarAsync<string>(
            "SELECT k::text FROM elarion_device_keys k WHERE device_id = $1", device.DeviceId);
        row.Should().Contain("aspnet-dp.v1:")
            .And.NotContain(Convert.ToHexStringLower(device.Key.Span))
            .And.NotContain(Convert.ToBase64String(device.Key.Span));
    }

    private static async Task ExecuteAsync(StoreTestHost host, string sql, params object[] parameters) {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters) command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        await command.ExecuteNonQueryAsync(Ct);
    }

    // Counts what is opened, runs a hook once before the next value is protected, and can write a scheme of its own.
    private sealed class HookedProtector(IColumnProtector inner) : IColumnProtector {
        public string? Scheme { get; init; }

        public Action? BeforeProtect { get; set; }

        public int Opened { get; private set; }

        public string? LastPurpose { get; private set; }

        public int LastLength { get; private set; }

        public ProtectedValue Protect(string purpose, string plaintext) {
            var hook = BeforeProtect;
            BeforeProtect = null;
            hook?.Invoke();
            var value = inner.Protect(purpose, plaintext);
            return Scheme is null ? value : ProtectedValue.FromStored(value.Stored.Replace(value.Scheme, Scheme));
        }

        public ColumnUnprotectResult Unprotect(string purpose, ProtectedValue value) {
            Opened++;
            LastPurpose = purpose;
            LastLength = value.Stored.Length;
            return inner.Unprotect(purpose, Scheme is null
                ? value
                : ProtectedValue.FromStored(value.Stored.Replace(Scheme, DataProtection.DataProtectionColumnProtector.SchemeId)));
        }
    }

    // What the device stores logged; everything else in the host is none of these tests' business.
    private sealed class CollectedLogs : ILoggerProvider {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

        public IReadOnlyList<string> Of(LogLevel level) {
            return [.. _entries.Where(entry => entry.Level == level).Select(static entry => entry.Message)];
        }

        public ILogger CreateLogger(string categoryName) {
            return new Collector(this, categoryName.StartsWith("Elarion.Devices", StringComparison.Ordinal));
        }

        public void Dispose() {
        }

        private sealed class Collector(CollectedLogs logs, bool collects) : ILogger {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) {
                return collects;
            }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) {
                if (collects) logs._entries.Enqueue((logLevel, formatter(state, exception)));
            }
        }
    }
}
