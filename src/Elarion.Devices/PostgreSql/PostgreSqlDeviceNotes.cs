namespace Elarion.Devices.PostgreSql;

/// <summary><see cref="IDeviceNotes"/> over the transactions of the device store.</summary>
internal sealed class PostgreSqlDeviceNotes(IDeviceStore store) : IDeviceNotes {
    /// <inheritdoc />
    public async ValueTask<IDeviceNotesWork> BeginAsync(CancellationToken cancellationToken) {
        return new Work(await store.BeginAsync(cancellationToken).ConfigureAwait(false));
    }

    private sealed class Work(IDeviceWork work) : IDeviceNotesWork {
        /// <inheritdoc />
        public async ValueTask AddAsync(string deviceId, string? tenantId, string kind, string message, DateTimeOffset at,
            CancellationToken cancellationToken) {
            await work.AddHistoryAsync([new DeviceHistoryDraft { DeviceId = deviceId, Kind = kind, At = at, Message = message }],
                cancellationToken).ConfigureAwait(false);
            work.Announce(DeviceChange.OfWork(deviceId, tenantId));
        }

        /// <inheritdoc />
        public ValueTask CommitAsync(CancellationToken cancellationToken) {
            return work.CommitAsync(cancellationToken);
        }

        /// <inheritdoc />
        public ValueTask DisposeAsync() {
            return work.DisposeAsync();
        }
    }
}
