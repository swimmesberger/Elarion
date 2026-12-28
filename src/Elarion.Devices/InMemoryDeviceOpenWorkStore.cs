namespace Elarion.Devices;

/// <summary>
/// Versions and commands in memory, beside <see cref="InMemoryDeviceStore"/>. It publishes no integration events, and a command
/// whose time is over ends when somebody next asks for any.
/// </summary>
internal sealed class InMemoryDeviceOpenWorkStore(
    InMemoryDeviceStore devices,
    DeviceChangeFeed feed,
    DeviceLinkWakes wakes,
    TimeProvider time) : IDeviceOpenWorkStore, IDeviceLinkStore {
    private readonly Dictionary<Guid, DeviceCommandEntry> _commands = [];
    private readonly Dictionary<string, DeviceConfigurationEntry> _configurations = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private long _lastSeq;

    public bool Serves(string? tenantId) {
        return true;
    }

    public ValueTask RaiseAsync(IReadOnlyCollection<string> deviceIds, CancellationToken cancellationToken) {
        lock (_lock) {
            foreach (var id in deviceIds) {
                var entry = Configuration(id);
                _configurations[id] = entry with { Wanted = entry.Wanted + 1 };
            }
        }

        foreach (var id in deviceIds) wakes.Wake(id);
        return ValueTask.CompletedTask;
    }

    public ValueTask<DeviceConfigurationEntry> FindConfigurationAsync(string deviceId, CancellationToken cancellationToken) {
        lock (_lock) return ValueTask.FromResult(Configuration(deviceId));
    }

    public ValueTask PutConfigurationAsync(DeviceConfigurationEntry configuration, string? tenantId,
        CancellationToken cancellationToken) {
        lock (_lock)
            _configurations[configuration.DeviceId] = configuration with {
                Wanted = Math.Max(configuration.Wanted, Configuration(configuration.DeviceId).Wanted)
            };
        Changed(configuration.DeviceId, tenantId);
        wakes.Wake(configuration.DeviceId);
        return ValueTask.CompletedTask;
    }

    public ValueTask<DeviceOpenWorkEntry> TakeOpenAsync(string deviceId, DateTimeOffset now, CancellationToken cancellationToken) {
        EndOverdue();
        DeviceOpenWorkEntry open;
        lock (_lock) {
            open = new DeviceOpenWorkEntry(Configuration(deviceId), Next(deviceId));
            if (open.Next is not { State: DeviceCommandState.Waiting } next) return ValueTask.FromResult(open);
            _commands[next.Id] = next = next with { State = DeviceCommandState.Sent, SentAt = now };
            open = open with { Next = next };
        }

        Changed(deviceId, open.Next.TenantId);
        return ValueTask.FromResult(open);
    }

    public ValueTask<bool> AddCommandAsync(DeviceCommandEntry command, bool replace, CancellationToken cancellationToken) {
        EndOverdue();
        lock (_lock) {
            var open = _commands.Values.Where(other => other.DeviceId == command.DeviceId && other.IsOpen).ToArray();
            var replaced = open.Where(other =>
                replace && other.State == DeviceCommandState.Waiting && other.Name == command.Name).ToArray();
            if (open.Length - replaced.Length >= DeviceCommandLimits.MaxOpen) return ValueTask.FromResult(false);
            foreach (var other in replaced)
                _commands[other.Id] = other with { State = DeviceCommandState.Cancelled, EndedAt = command.CreatedAt };
            _commands[command.Id] = command with { Seq = ++_lastSeq };
        }

        Changed(command.DeviceId, command.TenantId);
        wakes.Wake(command.DeviceId);
        return ValueTask.FromResult(true);
    }

    public ValueTask<DeviceCommandEntry?> FindCommandAsync(Guid id, CancellationToken cancellationToken) {
        EndOverdue();
        lock (_lock) return ValueTask.FromResult(_commands.GetValueOrDefault(id));
    }

    public ValueTask<IReadOnlyList<DeviceCommandEntry>> ListCommandsAsync(string deviceId, long? before, int limit,
        CancellationToken cancellationToken) {
        EndOverdue();
        lock (_lock)
            return ValueTask.FromResult<IReadOnlyList<DeviceCommandEntry>>(_commands.Values
                .Where(command => command.DeviceId == deviceId && (before is null || command.Seq < before))
                .OrderByDescending(static command => command.Seq).Take(limit).ToArray());
    }

    public ValueTask<DeviceCommandEntry?> CancelCommandAsync(Guid id, CancellationToken cancellationToken) {
        EndOverdue();
        return ValueTask.FromResult(End(id, static command => command.State == DeviceCommandState.Waiting,
            command => command with { State = DeviceCommandState.Cancelled, EndedAt = DeviceTimes.Now(time) }));
    }

    public ValueTask MarkRunningAsync(Guid id, string deviceId, DateTimeOffset now, CancellationToken cancellationToken) {
        DeviceCommandEntry? found;
        lock (_lock) {
            found = _commands.GetValueOrDefault(id);
            if (found is not { State: DeviceCommandState.Waiting or DeviceCommandState.Sent } || found.DeviceId != deviceId)
                return ValueTask.CompletedTask;
            _commands[id] = found with {
                State = DeviceCommandState.Running, SentAt = found.SentAt ?? now, ExpiresAt = now + found.RunsFor
            };
        }

        Changed(deviceId, found.TenantId);
        return ValueTask.CompletedTask;
    }

    public ValueTask EndCommandAsync(Guid id, string deviceId, DeviceCommandState state, string? result, string? error,
        DateTimeOffset now, CancellationToken cancellationToken) {
        End(id, command => command.IsOpen && command.DeviceId == deviceId,
            command => command with { State = state, Result = result, Error = error, EndedAt = now });
        return ValueTask.CompletedTask;
    }

    public ValueTask<long> NextLinkAsync(string deviceId, CancellationToken cancellationToken) {
        return devices.NextLinkAsync(deviceId, cancellationToken);
    }

    public async ValueTask<IReadOnlyDictionary<string, long>> FindLinksAsync(IReadOnlyCollection<string> deviceIds,
        CancellationToken cancellationToken) {
        return (await devices.FindManyAsync(deviceIds, cancellationToken).ConfigureAwait(false))
            .ToDictionary(static device => device.Id, static device => device.Status?.Link ?? 0, StringComparer.Ordinal);
    }

    public ValueTask<IReadOnlyCollection<DeviceLinkPeek>> PeekAsync(IReadOnlyCollection<DeviceIdentity> devices,
        CancellationToken cancellationToken) {
        EndOverdue();
        lock (_lock)
            return ValueTask.FromResult<IReadOnlyCollection<DeviceLinkPeek>>(devices.Select(device =>
                new DeviceLinkPeek(device.Id, Configuration(device.Id).Wanted, Next(device.Id)?.Id)).ToArray());
    }

    public ValueTask DeleteEndedAsync(DateTimeOffset before, CancellationToken cancellationToken) {
        EndOverdue();
        lock (_lock)
            foreach (var command in _commands.Values.Where(command => command.EndedAt < before).ToArray())
                _commands.Remove(command.Id);
        return ValueTask.CompletedTask;
    }

    private void EndOverdue() {
        var now = DeviceTimes.Now(time);
        Guid[] overdue;
        lock (_lock) overdue = [.. _commands.Values.Where(IsOverdue).Select(static command => command.Id)];
        foreach (var id in overdue)
            End(id, IsOverdue, command => command with { State = DeviceCommandState.Expired, EndedAt = now });

        bool IsOverdue(DeviceCommandEntry command) {
            return command.State == DeviceCommandState.Waiting ? now > command.SendableUntil : command.IsOpen && now >= command.OverdueAt;
        }
    }

    private DeviceCommandEntry? End(Guid id, Func<DeviceCommandEntry, bool> which, Func<DeviceCommandEntry, DeviceCommandEntry> end) {
        DeviceCommandEntry? ended;
        lock (_lock) {
            ended = _commands.GetValueOrDefault(id);
            if (ended is null || !which(ended)) return null;
            _commands[id] = ended = end(ended);
        }

        Changed(ended.DeviceId, ended.TenantId);
        wakes.Wake(ended.DeviceId);
        return ended;
    }

    private DeviceConfigurationEntry Configuration(string deviceId) {
        return _configurations.GetValueOrDefault(deviceId) ?? DeviceConfigurationEntry.None(deviceId);
    }

    private DeviceCommandEntry? Next(string deviceId) {
        return _commands.Values.Where(command => command.DeviceId == deviceId && command.IsOpen)
            .OrderBy(static command => command.State == DeviceCommandState.Waiting).ThenBy(static command => command.Seq)
            .FirstOrDefault();
    }

    private void Changed(string deviceId, string? tenantId) {
        feed.Changed(DeviceChange.OfWork(deviceId, tenantId));
    }
}
