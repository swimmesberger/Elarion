using Elarion.Sql;

namespace Elarion.Devices.Updates;

/// <summary>
/// An image, read from its row in parts of 256 KB. Each part is a statement of its own, so a device on a slow network holds no
/// connection to the database between them, and one that is offered the release no longer gets no further part.
/// </summary>
/// <param name="session">The application's own store, where the release is.</param>
/// <param name="devices">The store the device is in.</param>
/// <param name="releaseId">The release.</param>
/// <param name="deviceId">The device.</param>
/// <param name="size">The size of the image.</param>
internal sealed class DeviceImageStream(ISqlOwnStoreSession session, ISqlSession devices, Guid releaseId, string deviceId, int size)
    : Stream {
    internal const int PartBytes = 256 * 1024;

    /// <summary>Whether a device is offered a release: its rollout runs, and the device has not ended the update.</summary>
    public static SqlStatement IsOffered(Guid releaseId, string deviceId) {
        return new SqlStatement(
            $"""
             EXISTS (SELECT 1 FROM {DeviceUpdateRow.Table} u
                 JOIN {DeviceRolloutRow.Table} o ON o.id = u.rollout_id AND o.state = 0 AND o.release_id = {releaseId}
                 WHERE u.device_id = {deviceId} AND u.state = 0)
             """);
    }

    /// <summary>Whether the device may still have anything: it is active.</summary>
    public static Task<bool> IsActiveAsync(ISqlSession devices, string deviceId, CancellationToken cancellationToken) {
        return devices.QueryValueAsync<bool>(
            $"SELECT EXISTS (SELECT 1 FROM elarion_devices WHERE device_id = {deviceId} AND state = 1)", cancellationToken);
    }

    private byte[] _part = [];
    private long _partStart;
    private long _position;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => size;

    public override long Position {
        get => _position;
        set {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
        if (_position >= size || buffer.IsEmpty) return 0;
        if (_position < _partStart || _position >= _partStart + _part.Length) {
            var from = (int)_position;
            var row = !await IsActiveAsync(devices, deviceId, cancellationToken).ConfigureAwait(false) ? null : await session.QueryFirstOrDefaultAsync<DeviceImagePartRow>(
                    $"""
                     SELECT id, substring(image FROM {from + 1} FOR {PartBytes}) AS part FROM {DeviceReleaseRow.Table}
                     WHERE id = {releaseId} AND {IsOffered(releaseId, deviceId)}
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
            if (row is not { Part.Length: > 0 }) throw new IOException("The release is offered to this device no longer.");
            (_part, _partStart) = (row.Part, from);
        }

        var read = _part.AsMemory((int)(_position - _partStart));
        if (read.Length > buffer.Length) read = read[..buffer.Length];
        read.CopyTo(buffer);
        _position += read.Length;
        return read.Length;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override int Read(byte[] buffer, int offset, int count) {
        throw new NotSupportedException("An image is read asynchronously.");
    }

    public override long Seek(long offset, SeekOrigin origin) {
        return Position = offset + origin switch {
            SeekOrigin.Current => _position,
            SeekOrigin.End => size,
            _ => 0
        };
    }

    public override void Flush() {
    }

    public override void SetLength(long value) {
        throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) {
        throw new NotSupportedException();
    }
}
