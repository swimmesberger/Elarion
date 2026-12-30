using System.Text.Json;

namespace Elarion.Devices;

/// <summary>
/// The devices in memory, for tests and single-node demos: one call after the other, each complete, none in a unit of work,
/// and all of them gone with the process.
/// </summary>
internal sealed class InMemoryDeviceStore(DeviceKinds kinds, DeviceChangeFeed feed) : IDeviceStore, IDeviceCredentialStore, IDevicePresenceStore,
    IDisposable {
    private readonly Dictionary<string, DeviceCodeEntry> _codes = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, DeviceEntry> _devices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);
    private readonly List<(DeviceHistoryEntry Entry, string DeviceId, string? Key)> _history = [];
    private readonly Dictionary<string, DeviceStatusEntry> _statuses = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Json, DateTimeOffset At)> _documents = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly DeviceChangeFeed _feed = feed;
    private long _lastEntry;

    public async ValueTask<IDeviceWork> BeginAsync(CancellationToken cancellationToken) {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Work(this);
    }

    public async ValueTask<DeviceEntry?> FindAsync(string deviceId, CancellationToken cancellationToken) {
        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        return Find(deviceId);
    }

    async ValueTask<FoundDevice?> IDeviceCredentialStore.FindAsync(string deviceId, CancellationToken cancellationToken) {
        return await FindAsync(deviceId, cancellationToken).ConfigureAwait(false) is { } device ? new FoundDevice(device, null) : null;
    }

    public async ValueTask<IReadOnlyCollection<DeviceEntry>> FindManyAsync(IReadOnlyCollection<string> deviceIds,
        CancellationToken cancellationToken) {
        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        return deviceIds.Select(Find).OfType<DeviceEntry>().ToArray();
    }

    public async ValueTask<IReadOnlyList<DeviceEntry>> ListAsync(DeviceQuery query, int limit,
        CancellationToken cancellationToken) {
        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        return _devices.Keys.Select(Find).OfType<DeviceEntry>()
            .Where(device => (query.Kind is null || device.Kind == query.Kind)
                             && (query.State is null || device.State == query.State)
                             && (query.Presence is null || kinds.PresenceOf(device) == query.Presence)
                             && (query.SoftwareVersion is null || device.Status?.SoftwareVersion == query.SoftwareVersion)
                             && (query.Search is null || Contains(device.Name) || Contains(device.Id)
                                 || Contains(device.HardwareId))
                             && (query.After is null || string.CompareOrdinal(device.Id, query.After) > 0))
            .Take(limit).ToArray();

        bool Contains(string? text) {
            return text?.Contains(query.Search, StringComparison.OrdinalIgnoreCase) == true;
        }
    }

    public async ValueTask<(string Json, DateTimeOffset At)?> FindStatusAsync(string deviceId,
        CancellationToken cancellationToken) {
        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        return _documents.TryGetValue(deviceId, out var document) ? document : null;
    }

    public async ValueTask<IReadOnlyList<DeviceHistoryEntry>> ListHistoryAsync(string deviceId, long? before, int limit,
        CancellationToken cancellationToken) {
        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        return _history.Where(row => row.DeviceId == deviceId && (before is null || row.Entry.Id < before))
            .Select(static row => row.Entry).Reverse().Take(limit).ToArray();
    }

    public async ValueTask<IReadOnlySet<string>> WriteContactsAsync(IReadOnlyCollection<DeviceContact> contacts,
        CancellationToken cancellationToken) {
        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        foreach (var contact in contacts) {
            if (!_devices.ContainsKey(contact.DeviceId)) continue;
            var before = kinds.PresenceOf(Find(contact.DeviceId)!);
            var status = StatusOf(contact.DeviceId);
            var at = contact.At.AddTicks(-(contact.At.Ticks % TimeSpan.TicksPerMicrosecond));
            var back = status.OfflineSince is { } since && at > since - DevicePresenceService.Margin;
            _statuses[contact.DeviceId] = status with {
                LastSeenAt = status.LastSeenAt > at ? status.LastSeenAt : at,
                OfflineSince = back ? null : status.OfflineSince
            };
            if (back) Note(new DeviceHistoryDraft { DeviceId = contact.DeviceId, Kind = DeviceHistoryKinds.CameBack, At = at });
            var change = DeviceChange.Of(Find(contact.DeviceId)!, kinds);
            if (change.Presence != before) _feed.Changed(change);
        }

        return new HashSet<string>();
    }

    public async ValueTask MarkSilentAsync(IReadOnlyCollection<DeviceSilenceLimit> limits, DateTimeOffset now,
        Func<IReadOnlyList<SilentDevice>, CancellationToken, ValueTask<IReadOnlySet<string>>>? confirm, CancellationToken cancellationToken) {
        IReadOnlySet<string>? confirmed = null;
        if (confirm is not null) {
            IReadOnlyList<SilentDevice> silent;
            await using (await BeginAsync(cancellationToken).ConfigureAwait(false)) silent = Silent();
            if (silent.Count == 0) return;

            confirmed = await confirm(silent, cancellationToken).ConfigureAwait(false);
        }

        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        foreach (var device in Silent()) {
            if (confirmed?.Contains(device.DeviceId) == false) continue;

            _statuses[device.DeviceId] = StatusOf(device.DeviceId) with { OfflineSince = now };
            Note(new DeviceHistoryDraft { DeviceId = device.DeviceId, Kind = DeviceHistoryKinds.WentOffline, At = now });
            _feed.Changed(DeviceChange.Of(Find(device.DeviceId)!, kinds));
        }

        List<SilentDevice> Silent() {
            var silent = new List<SilentDevice>();
            foreach (var limit in limits)
                foreach (var device in _devices.Values)
                    if (device.Kind == limit.Kind && device.State == DeviceState.Active
                                                  && StatusOf(device.Id) is { OfflineSince: null, LastSeenAt: { } seen } status
                                                  && new SilentDevice(device.Id, device.Kind, seen, status.WatchedFrom) is var found
                                                  && now - found.Since > limit.OfflineAfter)
                        silent.Add(found);
            return silent;
        }
    }

    public async ValueTask DeleteHistoryAsync(DateTimeOffset before, CancellationToken cancellationToken) {
        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        _history.RemoveAll(row => row.Entry.At < before);
    }

    public async ValueTask RecordRefusalAsync(string deviceId, string knownDeviceId, DateTimeOffset at,
        CancellationToken cancellationToken) {
        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        if (_devices.TryGetValue(deviceId, out var device)) {
            _devices[deviceId] = device with { RefusedAt = at, RefusedFor = knownDeviceId };
            Note(new DeviceHistoryDraft {
                DeviceId = deviceId, Kind = DeviceHistoryKinds.Refused, At = at, Message = knownDeviceId
            });
            _feed.Changed(DeviceChange.Of(Find(deviceId)!, kinds));
        }
    }

    public async ValueTask PromoteTokenAsync(string deviceId, string nextTokenHash, CancellationToken cancellationToken) {
        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        if (_devices.TryGetValue(deviceId, out var device) && device.NextTokenHash == nextTokenHash)
            _devices[deviceId] = device with { TokenHash = nextTokenHash, NextTokenHash = null };
    }

    public async ValueTask<(FoundDevice Found, ReadOnlyMemory<byte> Key)?> FindKeyAsync(string deviceId,
        CancellationToken cancellationToken) {
        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        return _devices.TryGetValue(deviceId, out var device) && _keys.TryGetValue(deviceId, out var key)
            ? (new FoundDevice(device, null), key)
            : null;
    }

    public void Dispose() {
        _turn.Dispose();
    }

    private DeviceEntry? Find(string deviceId) {
        return _devices.TryGetValue(deviceId, out var device)
            ? device with { Status = _statuses.GetValueOrDefault(deviceId) }
            : null;
    }

    /// <summary>Counts a new link of a device that exists (spec 0121, FR-032).</summary>
    public async ValueTask<long> NextLinkAsync(string deviceId, CancellationToken cancellationToken) {
        await using var work = await BeginAsync(cancellationToken).ConfigureAwait(false);
        if (Find(deviceId) is null)
            throw new InvalidOperationException($"The device '{deviceId}' does not exist, so it has no link.");
        var status = StatusOf(deviceId);
        _statuses[deviceId] = status with { Link = status.Link + 1 };
        await work.CommitAsync(cancellationToken).ConfigureAwait(false);
        return status.Link + 1;
    }

    private DeviceStatusEntry StatusOf(string deviceId) {
        return _statuses.GetValueOrDefault(deviceId) ?? new DeviceStatusEntry { DeviceId = deviceId };
    }

    private void Note(DeviceHistoryDraft draft) {
        JsonElement? data = null;
        if (draft.Data is { } json) {
            using var document = JsonDocument.Parse(json);
            data = document.RootElement.Clone();
        }

        _history.Add((new DeviceHistoryEntry {
            Id = ++_lastEntry, Source = draft.Source, Kind = draft.Kind, At = draft.At, DeviceAt = draft.DeviceAt,
            Message = draft.Message, Data = data
        }, draft.DeviceId, draft.Key));
    }

    // Holds the one turn there is, so its locks are nothing. A rule checks first and writes last, so there is nothing to
    // roll back.
    private sealed class Work(InMemoryDeviceStore store) : IDeviceWork {
        private readonly List<DeviceChange> _changes = [];
        private int _ended;

        public ValueTask<DeviceEntry?> FindAsync(string deviceId, CancellationToken cancellationToken) {
            return ValueTask.FromResult(store.Find(deviceId));
        }

        public ValueTask<IReadOnlyDictionary<string, DeviceEntry>> LockAsync(IReadOnlyCollection<string> deviceIds,
            CancellationToken cancellationToken) {
            return ValueTask.FromResult<IReadOnlyDictionary<string, DeviceEntry>>(deviceIds
                .Where(store._devices.ContainsKey)
                .ToDictionary(static id => id, id => store.Find(id)!, StringComparer.Ordinal));
        }

        public ValueTask<DeviceEntry?> LockHardwareAsync(string hardwareId,
            CancellationToken cancellationToken) {
            return ValueTask.FromResult(store._devices.Values.FirstOrDefault(device =>
                device.HardwareId == hardwareId && device.State != DeviceState.Retired));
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
            store._statuses.Remove(deviceId);
            store._documents.Remove(deviceId);
            store._history.RemoveAll(row => row.DeviceId == deviceId);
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

        public ValueTask<DeviceStatusEntry> LockStatusAsync(string deviceId, CancellationToken cancellationToken) {
            return ValueTask.FromResult(store.StatusOf(deviceId));
        }

        public ValueTask PutStatusAsync(DeviceStatusEntry status, string? document, DateTimeOffset now,
            CancellationToken cancellationToken) {
            store._statuses[status.DeviceId] = status;
            if (document is not null) store._documents[status.DeviceId] = (document, now);
            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlySet<string>> FindHistoryKeysAsync(string deviceId, IReadOnlyCollection<string> keys,
            CancellationToken cancellationToken) {
            return ValueTask.FromResult<IReadOnlySet<string>>(store._history
                .Where(row => row.DeviceId == deviceId && row.Key is not null && keys.Contains(row.Key))
                .Select(static row => row.Key!).ToHashSet(StringComparer.Ordinal));
        }

        public ValueTask<IReadOnlyList<(DeviceHistorySource Source, string Kind)>> ListRecentHistoryAsync(string deviceId,
            DateTimeOffset since, int limit, CancellationToken cancellationToken) {
            return ValueTask.FromResult<IReadOnlyList<(DeviceHistorySource, string)>>(store._history
                .Where(row => row.DeviceId == deviceId && row.Entry.At > since).Reverse().Take(limit)
                .Select(static row => (row.Entry.Source, row.Entry.Kind)).ToArray());
        }

        public ValueTask AddHistoryAsync(IReadOnlyCollection<DeviceHistoryDraft> entries,
            CancellationToken cancellationToken) {
            foreach (var entry in entries) store.Note(entry);
            return ValueTask.CompletedTask;
        }

        public void Announce(DeviceChange change) {
            _changes.Add(change);
        }

        public ValueTask CommitAsync(CancellationToken cancellationToken) {
            foreach (var change in _changes) store._feed.Changed(change);
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() {
            if (Interlocked.Exchange(ref _ended, 1) == 0) store._turn.Release();
            return ValueTask.CompletedTask;
        }
    }
}
