using AwesomeAssertions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Protection;
using Elarion.Devices;
using Elarion.Devices.PostgreSql;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Elarion.Tests.Protection;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>What spec 0111 asks of the devices on PostgreSQL beyond <see cref="DeviceContractTests"/>: units of work and
/// callers at the same time.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlDeviceStoreTests(PostgreSqlDevicesFixture fixture)
    : IClassFixture<PostgreSqlDevicesFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore, true)]
    [InlineData(StoreHost.EntityFrameworkCore, false)]
    [InlineData(StoreHost.Sql, true)]
    [InlineData(StoreHost.Sql, false)]
    public async Task EveryWrite_IsPartOfTheCallersUnitOfWork(StoreHost kind, bool commit) {
        var host = await fixture.GetHostAsync(kind);
        await using var caller = new DeviceCaller(host.Services);
        var toBlock = await caller.InStateAsync(DeviceState.Active);
        var toUnblock = await caller.InStateAsync(DeviceState.Blocked);
        var toRetire = await caller.InStateAsync(DeviceState.Active);
        var toRename = await caller.CreateAsync();
        var toPair = await caller.CreateAsync();
        var code = await caller.IssueAsync(toPair.Id);
        var token = DeviceToken.Create();
        var withToken = await caller.CreateAsync();
        var current = (await caller.PairAsync(withToken.Id, sendToken: false)).Token!;
        var next = DeviceToken.Create();
        var tag = Guid.CreateVersion7().ToString("N");
        var importId = Guid.CreateVersion7().ToString();
        string createdId, issued;

        await using (var scope = host.CreateScope()) {
            var devices = scope.Get<IDevices>();
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            createdId = (await devices.CreateAsync(new DeviceCreateOptions { Kind = "k", Name = "n" }, Ct)).Value.Id;
            issued = (await devices.IssueCodeAsync(createdId, cancellationToken: Ct)).Value.Code;
            await scope.WriteBusinessRowAsync(tag, Ct);
            await devices.BlockAsync(toBlock.Id, Ct);
            await devices.UnblockAsync(toUnblock.Id, Ct);
            await devices.RetireAsync(toRetire.Id, Ct);
            await devices.RenameAsync(toRename.Id, "renamed", Ct);
            (await devices.PairAsync(new DevicePairingRequest { Code = code.Code, Token = token }, Ct)).IsSuccess.Should().BeTrue();
            await devices.ReplaceTokenAsync(withToken.Id, next, Ct);
            await devices.ImportAsync(new DeviceImport {
                Id = importId, Kind = "k", Name = "n", TokenHash = DeviceToken.Hash("x")
            }, Ct);
            (await devices.FindAsync(createdId, Ct)).Should().NotBeNull("the caller sees its own writes");
            (await caller.Devices.FindAsync(createdId, Ct)).Should().BeNull("nobody else does yet");
            if (commit) await unitOfWork.CommitAsync(Ct);
            else await unitOfWork.RollbackAsync(Ct);
        }

        (await StateAsync(createdId)).Should().Be(commit ? DeviceState.Pending : null);
        (await host.CountBusinessRowsAsync(tag)).Should().Be(commit ? 1 : 0);
        (await StateAsync(toBlock.Id)).Should().Be(commit ? DeviceState.Blocked : DeviceState.Active);
        (await StateAsync(toUnblock.Id)).Should().Be(commit ? DeviceState.Active : DeviceState.Blocked);
        (await StateAsync(toRetire.Id)).Should().Be(commit ? DeviceState.Retired : DeviceState.Active);
        (await caller.Devices.FindAsync(toRename.Id, Ct))!.Name.Should().Be(commit ? "renamed" : toRename.Name);
        (await StateAsync(toPair.Id)).Should().Be(commit ? DeviceState.Active : DeviceState.Pending);
        (await StateAsync(importId)).Should().Be(commit ? DeviceState.Active : null);
        (await caller.SignsInAsync(withToken.Id, current)).Should().BeTrue();
        (await caller.SignsInAsync(withToken.Id, next)).Should().Be(commit);
        (await caller.Devices.PairAsync(new DevicePairingRequest { Code = issued }, Ct)).IsSuccess.Should().Be(commit);
        // Rolled back, the code still works; committed, this is the repeat of a device that lost the answer.
        (await caller.Devices.PairAsync(new DevicePairingRequest { Code = code.Code, Token = token }, Ct))
            .IsSuccess.Should().BeTrue();

        async Task<DeviceState?> StateAsync(string deviceId) {
            return (await caller.Devices.FindAsync(deviceId, Ct))?.State;
        }
    }

    // FR-009 and SC-004: whatever statement the server stops at, the same request succeeds afterwards.
    [Fact]
    public async Task APairingThatFailsAtAnyStatement_LeavesNothing_AndCanBeRepeated() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var caller = new DeviceCaller(host.Services);
        var chip = "chip-" + Guid.CreateVersion7().ToString("N");
        var known = await caller.CreateAsync();
        var before = (await caller.PairAsync(known.Id, sendToken: false, hardwareId: chip)).Token!;
        var stops = 0;
        for (var stopAt = 1;; stopAt++) {
            var created = await caller.CreateAsync();
            var code = await caller.IssueAsync(created.Id, adopt: true);
            var request = new DevicePairingRequest { Code = code.Code, HardwareId = chip, Token = DeviceToken.Create() };
            await using var failing = fixture.CreatePeer(host, services => {
                services.AddScoped<PostgreSqlDeviceStore>();
                services.AddScoped<IDeviceStore>(provider =>
                    new StoppingStore(provider.GetRequiredService<PostgreSqlDeviceStore>(), stopAt));
            });
            await using var failingCaller = new DeviceCaller(failing.Services);
            try {
                await failingCaller.Devices.PairAsync(request, Ct);
                break;
            }
            catch (StoppedException) {
                stops++;
            }

            (await caller.Devices.FindAsync(created.Id, Ct))!.State.Should().Be(DeviceState.Pending);
            (await caller.SignsInAsync(known.Id, before)).Should().BeTrue();
            (await caller.Devices.PairAsync(request, Ct)).Value.Device.Id.Should().Be(known.Id);
            (await caller.SignsInAsync(known.Id, request.Token)).Should().BeTrue();
            before = request.Token;
        }

        stops.Should().BeGreaterThan(8);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OfManyCallersWithOneCode_OneIsPaired(bool withHardware) {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.CreateAsync();
        var code = await caller.IssueAsync(device.Id);
        var tokens = Enumerable.Range(0, 50).Select(static _ => DeviceToken.Create()).ToArray();

        var results = await Task.WhenAll(tokens.Select(async token => {
            await using var one = new DeviceCaller(host.Services);
            return await one.Devices.PairAsync(new DevicePairingRequest {
                Code = code.Code, Token = token, HardwareId = withHardware ? "chip-" + token : null
            }, Ct);
        }));

        var winner = Array.FindIndex(results, static result => result.IsSuccess);
        results.Count(static result => result.IsSuccess).Should().Be(1);
        results.Where(static result => !result.IsSuccess).Should()
            .OnlyContain(static result => result.Error.Code == DeviceErrorCodes.CodeInvalid);
        for (var index = 0; index < tokens.Length; index++)
            (await caller.SignsInAsync(device.Id, tokens[index])).Should().Be(index == winner);
    }

    [Fact]
    public async Task OfTwoDevicesPairedWithOneChipAtOnce_OneIsPaired() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        for (var round = 0; round < 10; round++) {
            await using var caller = new DeviceCaller(host.Services);
            var chip = "chip-" + Guid.CreateVersion7().ToString("N");
            var codes = new List<DevicePairingCode>();
            for (var index = 0; index < 4; index++) codes.Add(await caller.IssueAsync((await caller.CreateAsync()).Id));

            var results = await Task.WhenAll(codes.Select(async code => {
                await using var one = new DeviceCaller(host.Services);
                return await one.Devices.PairAsync(new DevicePairingRequest { Code = code.Code, HardwareId = chip }, Ct);
            }));

            results.Count(static result => result.IsSuccess).Should().Be(1);
            results.Where(static result => !result.IsSuccess).Should()
                .OnlyContain(static result => result.Error.Code == DeviceErrorCodes.HardwareKnown);
        }
    }

    [Fact]
    public async Task PairingIssuingAndAdoptingAtOnce_DoNotWaitForEachOther() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var caller = new DeviceCaller(host.Services);
        var chip = "chip-" + Guid.CreateVersion7().ToString("N");
        var known = await caller.CreateAsync();
        await caller.PairAsync(known.Id, hardwareId: chip);
        var others = new List<(Device Device, DevicePairingCode Code)>();
        for (var index = 0; index < 15; index++) {
            var device = await caller.CreateAsync();
            others.Add((device, await caller.IssueAsync(device.Id, adopt: true)));
        }

        // A deadlock is an exception of the statement PostgreSQL gives up, so finishing is the assertion.
        await Task.WhenAll(others.SelectMany(other => new Func<IDevices, Task>[] {
            async devices => await devices.PairAsync(
                new DevicePairingRequest { Code = other.Code.Code, HardwareId = chip }, Ct),
            async devices => await devices.IssueCodeAsync(other.Device.Id, cancellationToken: Ct),
            async devices => await devices.IssueCodeAsync(known.Id, cancellationToken: Ct),
            async devices => await devices.RenameAsync(known.Id, "x", Ct)
        }).Select(async work => {
            await using var one = new DeviceCaller(host.Services);
            await work(one.Devices);
        }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusal_IsRecorded_WhenThePairingHandlerIsRolledBack(bool handlerLockedTheDevice) {
        var logs = new CollectedLogs("Elarion.Devices");
        var shared = await fixture.GetHostAsync(StoreHost.Sql);
        await using var host = fixture.CreatePeer(shared, services => services.AddSingleton<ILoggerProvider>(logs));
        await using var caller = new DeviceCaller(host.Services);
        var chip = "chip-" + Guid.CreateVersion7().ToString("N");
        var known = await caller.CreateAsync();
        await caller.PairAsync(known.Id, hardwareId: chip);
        var created = await caller.CreateAsync();
        var code = await caller.IssueAsync(created.Id);

        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            if (handlerLockedTheDevice) await scope.Get<IDevices>().RenameAsync(created.Id, "locked", Ct);
            var refused = await scope.Get<IDevices>().PairAsync(
                new DevicePairingRequest { Code = code.Code, HardwareId = chip }, Ct);
            refused.Error.Code.Should().Be(DeviceErrorCodes.HardwareKnown);
            await unitOfWork.RollbackAsync(Ct);
        }

        var refusal = (await caller.Devices.FindAsync(created.Id, Ct))!.Refusal;
        if (handlerLockedTheDevice) {
            refusal.Should().BeNull();
            logs.Of(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain(known.Id).And.Contain(created.Id);
            return;
        }

        refusal!.KnownDeviceId.Should().Be(known.Id);
        logs.Of(LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task ARefusalOutsideAUnitOfWork_NeedsNoSecondConnection() {
        await using var host = fixture.CreatePeer(await fixture.GetHostAsync(StoreHost.Sql), poolSize: 1);
        var chip = "chip-" + Guid.CreateVersion7().ToString("N");
        string known, created;
        await using (var caller = new DeviceCaller(host.Services)) {
            known = (await caller.CreateAsync()).Id;
            await caller.PairAsync(known, hardwareId: chip);
            created = (await caller.CreateAsync()).Id;
            var code = await caller.IssueAsync(created);
            (await caller.Devices.PairAsync(new DevicePairingRequest { Code = code.Code, HardwareId = chip }, Ct))
                .Error.Code.Should().Be(DeviceErrorCodes.HardwareKnown);
        }

        await using var reader = new DeviceCaller(host.Services);
        (await reader.Devices.FindAsync(created, Ct))!.Refusal!.KnownDeviceId.Should().Be(known);
    }

    [Fact]
    public async Task ExpiredCodes_AreRemovedByIssuing_ButNotOneThatCanBeRepeated() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var caller = new DeviceCaller(host.Services);
        for (var index = 0; index < 250; index++)
            await caller.IssueAsync((await caller.CreateAsync()).Id, TimeSpan.FromMinutes(1));
        var repeatable = await caller.CreateAsync();
        var code = await caller.IssueAsync(repeatable.Id, TimeSpan.FromHours(1));
        var request = new DevicePairingRequest { Code = code.Code, Token = DeviceToken.Create() };
        await caller.Devices.PairAsync(request, Ct);
        caller.Time.Advance(TimeSpan.FromMinutes(5));

        for (var index = 0; index < 3; index++) await caller.IssueAsync((await caller.CreateAsync()).Id);

        (await host.ScalarAsync<long>("SELECT count(*) FROM elarion_device_pairing_codes")).Should().Be(4);
        (await caller.Devices.PairAsync(request, Ct)).IsSuccess.Should().BeTrue();
    }

    // FR-025.
    [Fact]
    public async Task AChange_HoldsForTheNextRequest_OnAnotherNode() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var peer = fixture.CreatePeer(host);
        await using var caller = new DeviceCaller(host.Services);
        await using var elsewhere = new DeviceCaller(peer.Services);
        var device = await caller.CreateAsync();
        var token = (await caller.PairAsync(device.Id, sendToken: false)).Token!;
        (await elsewhere.SignsInAsync(device.Id, token)).Should().BeTrue();

        await caller.Devices.BlockAsync(device.Id, Ct);
        (await elsewhere.SignsInAsync(device.Id, token)).Should().BeFalse();
        await caller.Devices.UnblockAsync(device.Id, Ct);
        (await elsewhere.SignsInAsync(device.Id, token)).Should().BeTrue();
        await caller.Devices.RetireAsync(device.Id, Ct);
        (await elsewhere.Credentials.VerifyTokenAsync(device.Id, token, Ct)).Should().BeNull();
    }

    // FR-020 and SC-002.
    [Fact]
    public async Task NoTable_HoldsAToken() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.CreateAsync();
        var token = (await caller.PairAsync(device.Id, sendToken: false)).Token!;
        var next = (await caller.Devices.ReplaceTokenAsync(device.Id, cancellationToken: Ct)).Value.Token!;

        var dump = await host.ScalarAsync<string>(
            "SELECT (SELECT string_agg(d::text, '') FROM elarion_devices d) "
            + "|| (SELECT string_agg(c::text, '') FROM elarion_device_pairing_codes c)");

        dump.Should().Contain(DeviceToken.Hash(token)).And.Contain(DeviceToken.Hash(next))
            .And.NotContain(token).And.NotContain(next);
    }

    [Fact]
    public void NoRecord_PrintsItsSecret() {
        var secret = DeviceToken.Create();
        var device = new Device {
            Id = "d", Kind = "k", Name = "n", State = DeviceState.Active, CreatedAt = DateTimeOffset.UtcNow
        };

        new DevicePairingRequest { Code = secret, Token = secret }.ToString().Should().NotContain(secret);
        new DevicePairing { Device = device, IssuedForDeviceId = "d", Token = secret }.ToString().Should().NotContain(secret);
        new DeviceTokenReplacement { Device = device, Token = secret }.ToString().Should().NotContain(secret);
        new DevicePairingCode { Code = secret, DeviceId = "d", ExpiresAt = default }.ToString().Should().NotContain(secret);
    }

    [Fact]
    public async Task TheTables_HaveThePublishedNamesAndIndexes() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);

        (await ColumnsAsync("elarion_devices")).Should().Be(
            "created_at,credential_generation,device_id,hardware_id,kind,kind_assigned,name,next_token_hash,paired_at,"
            + "refused_at,refused_for,state,tenant_id,token_hash");
        (await ColumnsAsync("elarion_device_keys")).Should().Be("created_on_utc,device_id,key,protected_key");
        (await ColumnsAsync("elarion_device_pairing_codes")).Should().Be(
            "adopt,code_hash,created_on_utc,device_id,expires_on_utc,paired_device_id,repeat_until,used_token_hash");
        (await ColumnsAsync("elarion_device_status")).Should().Be(
            "device_id,hardware_model,last_seen_at,link,offline_since,protocol_version,restart_reason,software_version,"
            + "started_at,status,status_at,uptime_at,watched_from");
        (await ColumnsAsync("elarion_device_history")).Should().Be(
            "at,data,device_at,device_id,entry_key,id,kind,message,source");
        (await ColumnsAsync("elarion_device_configurations")).Should().Be(
            "applied,applied_at,device_id,error,failed,failed_at,wanted");
        (await ColumnsAsync("elarion_device_commands")).Should().Be(
            "arguments,created_at,device_id,ended_at,error,expires_at,id,kind,name,result,runs_for,sent_at,seq,state,tenant_id");
        (await host.ScalarAsync<string>(
            "SELECT string_agg(indexname, ',' ORDER BY indexname COLLATE \"C\") FROM pg_indexes "
            + "WHERE tablename LIKE 'elarion_device%' AND tablename NOT LIKE '%_schema_history'")).Should().Be(
            "IX_elarion_device_commands_device_id_seq,IX_elarion_device_commands_ended_at,"
            + "IX_elarion_device_commands_expires_at,IX_elarion_device_commands_open,IX_elarion_device_history_at,IX_elarion_device_history_device_id_id,"
            + "IX_elarion_device_pairing_codes_device_id,IX_elarion_device_pairing_codes_expires_on_utc,"
            + "IX_elarion_device_pairing_codes_paired_device_id,IX_elarion_devices_tenant_id_device_id,"
            + "PK_elarion_device_commands,PK_elarion_device_configurations,PK_elarion_device_history,PK_elarion_device_keys,PK_elarion_device_pairing_codes,PK_elarion_device_status,"
            + "PK_elarion_devices,UX_elarion_device_commands_sent,UX_elarion_device_history_entry_key,UX_elarion_devices_hardware_id");

        Task<string> ColumnsAsync(string table) {
            return host.ScalarAsync<string>(
                "SELECT string_agg(column_name, ',' ORDER BY column_name) FROM information_schema.columns "
                + "WHERE table_name = $1", table);
        }
    }

    // Stops at the n-th thing the pairing does, as a server that dies there would.
    private sealed class StoppingStore(PostgreSqlDeviceStore inner, int stopAt) : IDeviceStore {
        public ValueTask<DeviceEntry?> FindAsync(string deviceId, CancellationToken cancellationToken) {
            return inner.FindAsync(deviceId, cancellationToken);
        }

        public ValueTask<IReadOnlyCollection<DeviceEntry>> FindManyAsync(IReadOnlyCollection<string> deviceIds,
            CancellationToken cancellationToken) {
            return inner.FindManyAsync(deviceIds, cancellationToken);
        }

        public ValueTask<IReadOnlyList<DeviceEntry>> ListAsync(DeviceQuery query, string? tenant, int limit,
            CancellationToken cancellationToken) {
            return inner.ListAsync(query, tenant, limit, cancellationToken);
        }

        public ValueTask<(string Json, DateTimeOffset At)?> FindStatusAsync(string deviceId,
            CancellationToken cancellationToken) {
            return inner.FindStatusAsync(deviceId, cancellationToken);
        }

        public ValueTask<IReadOnlyList<DeviceHistoryEntry>> ListHistoryAsync(string deviceId, long? before, int limit,
            CancellationToken cancellationToken) {
            return inner.ListHistoryAsync(deviceId, before, limit, cancellationToken);
        }

        public async ValueTask<IDeviceWork> BeginAsync(CancellationToken cancellationToken) {
            return new StoppingWork(await inner.BeginAsync(cancellationToken), stopAt);
        }

        public ValueTask RecordRefusalAsync(string deviceId, string knownDeviceId, DateTimeOffset at,
            CancellationToken cancellationToken) {
            return inner.RecordRefusalAsync(deviceId, knownDeviceId, at, cancellationToken);
        }
    }

    private sealed class StoppedException : Exception;

    private sealed class StoppingWork(IDeviceWork inner, int stopAt) : IDeviceWork {
        public void Announce(DeviceChange change) {
            inner.Announce(change);
        }

        private int _count;

        private IDeviceWork Next() {
            return ++_count == stopAt ? throw new StoppedException() : inner;
        }

        public ValueTask<DeviceEntry?> FindAsync(string deviceId, CancellationToken cancellationToken) =>
            Next().FindAsync(deviceId, cancellationToken);

        public ValueTask<IReadOnlyDictionary<string, DeviceEntry>> LockAsync(IReadOnlyCollection<string> deviceIds,
            CancellationToken cancellationToken) => Next().LockAsync(deviceIds, cancellationToken);

        public ValueTask<DeviceEntry?> LockHardwareAsync(string? tenant, string hardwareId,
            CancellationToken cancellationToken) => Next().LockHardwareAsync(tenant, hardwareId, cancellationToken);

        public ValueTask<bool> InsertAsync(DeviceEntry device, CancellationToken cancellationToken) =>
            Next().InsertAsync(device, cancellationToken);

        public ValueTask UpdateAsync(DeviceEntry device, CancellationToken cancellationToken) =>
            Next().UpdateAsync(device, cancellationToken);

        public ValueTask DeleteAsync(string deviceId, CancellationToken cancellationToken) =>
            Next().DeleteAsync(deviceId, cancellationToken);

        public ValueTask<DeviceCodeEntry?> FindCodeAsync(string codeHash, CancellationToken cancellationToken) =>
            Next().FindCodeAsync(codeHash, cancellationToken);

        public ValueTask<DeviceCodeEntry?> LockCodeAsync(string codeHash, CancellationToken cancellationToken) =>
            Next().LockCodeAsync(codeHash, cancellationToken);

        public ValueTask<bool> InsertCodeAsync(DeviceCodeEntry code, CancellationToken cancellationToken) =>
            Next().InsertCodeAsync(code, cancellationToken);

        public ValueTask UseCodeAsync(DeviceCodeEntry code, CancellationToken cancellationToken) =>
            Next().UseCodeAsync(code, cancellationToken);

        public ValueTask<int> DeleteCodesAsync(string deviceId, string? exceptHash, DateTimeOffset now,
            CancellationToken cancellationToken) => Next().DeleteCodesAsync(deviceId, exceptHash, now, cancellationToken);

        public ValueTask DeleteExpiredCodesAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken) =>
            Next().DeleteExpiredCodesAsync(now, limit, cancellationToken);

        public ValueTask PutKeyAsync(string deviceId, ReadOnlyMemory<byte> key, DateTimeOffset now,
            CancellationToken cancellationToken) => Next().PutKeyAsync(deviceId, key, now, cancellationToken);

        public ValueTask DeleteKeyAsync(string deviceId, CancellationToken cancellationToken) =>
            Next().DeleteKeyAsync(deviceId, cancellationToken);

        public ValueTask<DeviceStatusEntry> LockStatusAsync(string deviceId, CancellationToken cancellationToken) =>
            Next().LockStatusAsync(deviceId, cancellationToken);

        public ValueTask PutStatusAsync(DeviceStatusEntry status, string? document, DateTimeOffset now,
            CancellationToken cancellationToken) => Next().PutStatusAsync(status, document, now, cancellationToken);

        public ValueTask<IReadOnlySet<string>> FindHistoryKeysAsync(string deviceId, IReadOnlyCollection<string> keys,
            CancellationToken cancellationToken) => Next().FindHistoryKeysAsync(deviceId, keys, cancellationToken);

        public ValueTask<IReadOnlyList<(DeviceHistorySource Source, string Kind)>> ListRecentHistoryAsync(string deviceId,
            DateTimeOffset since, int limit, CancellationToken cancellationToken) =>
            Next().ListRecentHistoryAsync(deviceId, since, limit, cancellationToken);

        public ValueTask AddHistoryAsync(IReadOnlyCollection<DeviceHistoryDraft> entries,
            CancellationToken cancellationToken) => Next().AddHistoryAsync(entries, cancellationToken);

        public ValueTask CommitAsync(CancellationToken cancellationToken) => Next().CommitAsync(cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

/// <summary>FR-039: the devices of a host with a store per tenant are in the catalog, and each call commits by itself.</summary>
[Trait("Category", "Integration")]
public sealed class TenantStoreDeviceTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task APairingWhoseHandlerFails_IsRepeatedByTheDevice() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        await using var host = TenantHost.Create(services => {
            services.AddLogging();
            services.AddElarionPostgreSqlTenantStores(catalog);
            services.AddSingleton<TimeProvider>(DeviceClock.Create());
            services.AddElarionPostgreSqlDevices();
        });
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await using var acme = new DeviceCaller(host.Services, "acme");
        var device = await acme.CreateAsync();
        var code = await acme.IssueAsync(device.Id);
        var request = new DevicePairingRequest { Code = code.Code, Token = DeviceToken.Create() };

        await using (var handler = new DeviceCaller(host.Services, "acme")) {
            await using var unitOfWork = await handler.Services.GetRequiredService<IUnitOfWork>()
                .BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await handler.Devices.PairAsync(request, Ct)).IsSuccess.Should().BeTrue();
            await unitOfWork.RollbackAsync(Ct);
        }

        (await acme.Devices.FindAsync(device.Id, Ct))!.State.Should().Be(DeviceState.Active);
        (await acme.SignsInAsync(device.Id, request.Token)).Should().BeTrue();
        await using var nobody = new DeviceCaller(host.Services);
        (await nobody.Devices.PairAsync(request, Ct)).Value.Device.TenantId.Should().Be("acme");
        await using var session = await host.Services.GetRequiredService<ISqlCatalogDatabase>().OpenSessionAsync(Ct);
        (await session.QueryValueAsync<long>($"SELECT count(*) FROM elarion_devices", Ct)).Should().Be(1);
    }
}

/// <summary>The devices on the shared store fixture, their tables created by their migration stream.</summary>
public sealed class PostgreSqlDevicesFixture : PostgreSqlStoreFixture {
    // One key ring for every host of the fixture, as the nodes of one deployment share it.
    private readonly IColumnProtector _protector = ProtectionTestKeys.Ephemeral();

    protected override void AddStore(IServiceCollection services) {
        services.AddSingleton<TimeProvider>(DeviceClock.Create());
        services.AddSingleton<ITenantResolver, NoTenantResolver>();
        services.AddElarionTenantScoping();
        services.AddElarionPostgreSqlDevices(static options => options.AllowDeviceKeys = true);
        services.AddSingleton(_protector);
        DeviceKindsUnderTest.Add(services);
    }
}
