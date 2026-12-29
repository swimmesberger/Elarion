using System.ComponentModel;

namespace Elarion.Devices;

/// <summary>
/// Notes in the history of a device what a package keeps of its own about devices, in the transaction that changes it: the updates
/// of their software, for one. <c>AddElarionPostgreSqlDevices</c> alone registers it, so a host has it when its devices are rows of
/// the application's PostgreSQL database.
/// </summary>
/// <remarks>For a package beside <c>Elarion.Devices</c>; an application reads the history with <see cref="IDevices"/>.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IDeviceNotes {
    /// <summary>
    /// Joins the unit of work that is open on the scope's catalog session, or begins one that
    /// <see cref="IDeviceNotesWork.CommitAsync"/> commits.
    /// </summary>
    /// <param name="cancellationToken">Cancels the beginning.</param>
    ValueTask<IDeviceNotesWork> BeginAsync(CancellationToken cancellationToken);
}

/// <summary>A transaction of <see cref="IDeviceNotes"/>. Disposed without a commit, it rolls back what it began.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IDeviceNotesWork : IAsyncDisposable {
    /// <summary>Adds an entry to the history of a device, and tells of the device once the transaction committed.</summary>
    /// <param name="deviceId">The device.</param>
    /// <param name="tenantId">Its tenant, or <see langword="null"/>.</param>
    /// <param name="kind">One of <see cref="DeviceHistoryKinds"/>.</param>
    /// <param name="message">What an operator reads, at most <see cref="DeviceReportEntry.MaxMessageLength"/> characters.</param>
    /// <param name="at">When it happened.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    ValueTask AddAsync(string deviceId, string? tenantId, string kind, string message, DateTimeOffset at,
        CancellationToken cancellationToken);

    /// <summary>Commits what <see cref="IDeviceNotes.BeginAsync"/> began; a joined unit of work is its owner's to commit.</summary>
    /// <param name="cancellationToken">Cancels the commit.</param>
    ValueTask CommitAsync(CancellationToken cancellationToken);
}
