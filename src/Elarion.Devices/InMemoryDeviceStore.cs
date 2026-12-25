namespace Elarion.Devices;

/// <summary>
/// The devices in memory, for tests and single-node demos: one call after the other, each complete, none in a unit of work,
/// and all of them gone with the process.
/// </summary>
internal sealed class InMemoryDeviceStore : IDeviceStore, IDeviceCredentialStore, IDisposable {
    private readonly Dictionary<string, DeviceCodeEntry> _codes = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, DeviceEntry> _devices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _turn = new(1, 1);

    public async ValueTask<IDeviceWork> BeginAsync(CancellationToken cancellationToken) {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Work(this);
    }

    public async ValueTask<DeviceEntry?> FindAsync(string deviceId, CancellationToken cancellationToken) {
        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        return _devices.GetValueOrDefault(deviceId);
    }

    public async ValueTask<IReadOnlyList<DeviceEntry>> ListAsync(DeviceQuery query, string? tenant, int limit,
        CancellationToken cancellationToken) {
        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        return _devices.Values
            .Where(device => (tenant is null || device.TenantId == tenant)
                             && (query.Kind is null || device.Kind == query.Kind)
                             && (query.State is null || device.State == query.State)
                             && (query.After is null || string.CompareOrdinal(device.Id, query.After) > 0))
            .Take(limit).ToArray();
    }

    public async ValueTask RecordRefusalAsync(string deviceId, string knownDeviceId, DateTimeOffset at,
        CancellationToken cancellationToken) {
        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        if (_devices.TryGetValue(deviceId, out var device))
            _devices[deviceId] = device with { RefusedAt = at, RefusedFor = knownDeviceId };
    }

    public async ValueTask PromoteTokenAsync(string deviceId, string nextTokenHash, CancellationToken cancellationToken) {
        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        if (_devices.TryGetValue(deviceId, out var device) && device.NextTokenHash == nextTokenHash)
            _devices[deviceId] = device with { TokenHash = nextTokenHash, NextTokenHash = null };
    }

    public async ValueTask<(DeviceEntry Device, ReadOnlyMemory<byte> Key)?> FindKeyAsync(string deviceId,
        CancellationToken cancellationToken) {
        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        return _devices.TryGetValue(deviceId, out var device) && _keys.TryGetValue(deviceId, out var key)
            ? (device, key)
            : null;
    }

    public void Dispose() {
        _turn.Dispose();
    }

    // Holds the one turn there is, so its locks are nothing. A rule checks first and writes last, so there is nothing to
    // roll back.
    private sealed class Work(InMemoryDeviceStore store) : IDeviceWork {
        private int _ended;

        public ValueTask<DeviceEntry?> FindAsync(string deviceId, CancellationToken cancellationToken) {
            return ValueTask.FromResult(store._devices.GetValueOrDefault(deviceId));
        }

        public ValueTask<IReadOnlyDictionary<string, DeviceEntry>> LockAsync(IReadOnlyCollection<string> deviceIds,
            CancellationToken cancellationToken) {
            return ValueTask.FromResult<IReadOnlyDictionary<string, DeviceEntry>>(deviceIds
                .Where(store._devices.ContainsKey)
                .ToDictionary(static id => id, id => store._devices[id], StringComparer.Ordinal));
        }

        public ValueTask<DeviceEntry?> LockHardwareAsync(string? tenant, string hardwareId,
            CancellationToken cancellationToken) {
            return ValueTask.FromResult(store._devices.Values.FirstOrDefault(device =>
                device.TenantId == tenant && device.HardwareId == hardwareId && device.State != DeviceState.Retired));
        }

        public ValueTask<bool> InsertAsync(DeviceEntry device, CancellationToken cancellationToken) {
            return ValueTask.FromResult(store._devices.TryAdd(device.Id, device));
        }

        public ValueTask UpdateAsync(DeviceEntry device, CancellationToken cancellationToken) {
            store._devices[device.Id] = device;
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteAsync(string deviceId, CancellationToken cancellationToken) {
            store._devices.Remove(deviceId);
            return ValueTask.CompletedTask;
        }

        public ValueTask<DeviceCodeEntry?> FindCodeAsync(string codeHash, CancellationToken cancellationToken) {
            return ValueTask.FromResult(store._codes.GetValueOrDefault(codeHash));
        }

        public ValueTask<DeviceCodeEntry?> LockCodeAsync(string codeHash, CancellationToken cancellationToken) {
            return FindCodeAsync(codeHash, cancellationToken);
        }

        public ValueTask<bool> InsertCodeAsync(DeviceCodeEntry code, CancellationToken cancellationToken) {
            return ValueTask.FromResult(store._codes.TryAdd(code.CodeHash, code));
        }

        public ValueTask UseCodeAsync(DeviceCodeEntry code, CancellationToken cancellationToken) {
            store._codes[code.CodeHash] = code;
            return ValueTask.CompletedTask;
        }

        public ValueTask<int> DeleteCodesAsync(string deviceId, string? exceptHash, DateTimeOffset now,
            CancellationToken cancellationToken) {
            var codes = store._codes.Values
                .Where(code => code.CodeHash != exceptHash && (code.DeviceId == deviceId || code.PairedDeviceId == deviceId))
                .ToArray();
            foreach (var code in codes) store._codes.Remove(code.CodeHash);
            return ValueTask.FromResult(codes.Count(code => code.ExpiresAt > now));
        }

        public ValueTask DeleteExpiredCodesAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken) {
            foreach (var code in store._codes.Values
                         .Where(code => code.ExpiresAt <= now && (code.RepeatUntil is null || code.RepeatUntil <= now))
                         .Take(limit).ToArray())
                store._codes.Remove(code.CodeHash);
            return ValueTask.CompletedTask;
        }

        public ValueTask PutKeyAsync(string deviceId, ReadOnlyMemory<byte> key, DateTimeOffset now,
            CancellationToken cancellationToken) {
            store._keys[deviceId] = key.ToArray();
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteKeyAsync(string deviceId, CancellationToken cancellationToken) {
            store._keys.Remove(deviceId);
            return ValueTask.CompletedTask;
        }

        public ValueTask CommitAsync(CancellationToken cancellationToken) {
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() {
            if (Interlocked.Exchange(ref _ended, 1) == 0) store._turn.Release();
            return ValueTask.CompletedTask;
        }
    }
}
