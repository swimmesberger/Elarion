using System.ComponentModel;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Messaging;

namespace Elarion.Devices;

/// <summary>
/// Something a device is to do once: a record marked with <see cref="ClientCommandAttribute"/> that implements
/// <see cref="IDeviceCommand{TKind}"/> or <see cref="IDeviceCommand{TKind, TResult}"/>. Its properties are the arguments, and one kind has a
/// name once.
/// </summary>
/// <remarks>
/// It is no <see cref="IClientCommand"/>, so only <see cref="IDeviceCommands"/> sends it, which asks the registry first (ADR-0293).
/// The arguments are stored in the clear and sent as JSON, so a secret belongs in the configuration instead (ADR-0280).
/// </remarks>
/// <example>
/// <code>
/// [ClientCommand("valve.open", Expires = "2m")]
/// public sealed record OpenValve(int Seconds) : IDeviceCommand&lt;Valve, ValveOpened&gt;;
/// </code>
/// </example>
public interface IDeviceCommand;

/// <summary>A command to devices of one kind, without a result.</summary>
/// <typeparam name="TKind">The class that declares the kind.</typeparam>
public interface IDeviceCommand<TKind> : IDeviceCommand where TKind : class;

/// <summary>A command to devices of one kind that answers something.</summary>
/// <typeparam name="TKind">The class that declares the kind.</typeparam>
/// <typeparam name="TResult">The type of the result, read with <see cref="IDeviceCommands.GetResultAsync{TResult}"/>.</typeparam>
public interface IDeviceCommand<TKind, TResult> : IDeviceCommand<TKind> where TKind : class;

/// <summary>
/// Sends commands to devices and says what became of them (spec 0121). A command is a row in the caller's unit of work: it is
/// sent when the caller commits, and never when it rolls back.
/// </summary>
/// <example>
/// <code>
/// var sent = await commands.SendAsync(valve.Id, new OpenValve(30), cancellationToken: ct);
/// if (!sent.IsSuccess) return sent.Error;
/// </code>
/// </example>
public interface IDeviceCommands {
    /// <summary>
    /// Sends a command: at once to a connected device, at its next contact to any other, and never after it expired. Its end is
    /// published as <see cref="DeviceCommandEnded"/>.
    /// </summary>
    /// <returns>
    /// The command's id; or <c>device.not_found</c>, <c>device.state</c> for a device that is not active,
    /// <c>device.command_unsupported</c> for one of another kind, and <c>device.commands_full</c> when
    /// <see cref="ClientCommandLimits.MaxOpen"/> of its commands are open.
    /// </returns>
    /// <exception cref="ArgumentException">The arguments are larger than <see cref="ClientCommandLimits.MaxBytes"/>.</exception>
    ValueTask<Result<Guid>> SendAsync(string deviceId, IDeviceCommand command, DeviceCommandOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>Reads a command; null when the caller sees none with this id.</summary>
    ValueTask<SentDeviceCommand?> FindAsync(Guid commandId, CancellationToken cancellationToken = default);

    /// <summary>The result of a command that succeeded, in the type its declaration names.</summary>
    /// <returns>
    /// <c>device.command_not_found</c>, <c>device.command_open</c> while it has not ended, <c>device.command_unsuccessful</c> with
    /// the device's error when it failed, expired or was cancelled.
    /// </returns>
    /// <exception cref="JsonException">What the device sent is not of the type.</exception>
    ValueTask<Result<TResult>> GetResultAsync<TResult>(Guid commandId, CancellationToken cancellationToken = default);

    /// <summary>Lists the commands of a device, the newest first; an empty page for a device the caller does not see.</summary>
    ValueTask<DeviceCommandPage> ListAsync(string deviceId, ClientCommandQuery? query = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels a command that was not sent yet; fails with <c>device.command_not_found</c>, or with <c>device.command_sent</c>
    /// for any other.
    /// </summary>
    ValueTask<Result<SentDeviceCommand>> CancelAsync(Guid commandId, CancellationToken cancellationToken = default);
}

/// <summary>What one call of <see cref="IDeviceCommands.SendAsync"/> says differently from the declaration.</summary>
public sealed record DeviceCommandOptions {
    /// <summary>Instead of <see cref="ClientCommandAttribute.Expires"/>.</summary>
    public TimeSpan? Expires { get; init; }
}

/// <summary>A command as Elarion keeps it.</summary>
public sealed record SentDeviceCommand {
    /// <summary>Its id, the same each time it is sent.</summary>
    public required Guid Id { get; init; }

    /// <summary>The device.</summary>
    public required string DeviceId { get; init; }

    /// <summary>The name it was declared with.</summary>
    public required string Name { get; init; }

    /// <summary>What became of it.</summary>
    public required ClientCommandState State { get; init; }

    /// <summary>Its arguments, a JSON object.</summary>
    public required JsonElement Arguments { get; init; }

    /// <summary>When <see cref="IDeviceCommands.SendAsync"/> was called.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When it expires; for one that runs, when it has to be finished.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>When it was first sent to the device.</summary>
    public DateTimeOffset? SentAt { get; init; }

    /// <summary>When it ended.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>What the device answered.</summary>
    public JsonElement? Result { get; init; }

    /// <summary>Why it failed, in the device's words.</summary>
    public string? Error { get; init; }
}

/// <summary>A page of the commands of a device, the newest first.</summary>
public sealed record DeviceCommandPage {
    /// <summary>The commands.</summary>
    public required IReadOnlyList<SentDeviceCommand> Items { get; init; }

    /// <summary>The <see cref="ClientCommandQuery.Before"/> of the next page; null on the last one.</summary>
    public long? Next { get; init; }
}

/// <summary>
/// A command to a device ended (spec 0121): published once, in the transaction that notes the end, and consumed in the tenant of
/// the device.
/// </summary>
/// <example>
/// <code>
/// [ConsumeEvent]
/// public async ValueTask HandleAsync(DeviceCommandEnded e, CancellationToken ct) {
///     if (e is { Name: "valve.open", State: ClientCommandState.Expired }) { … }
/// }
/// </code>
/// </example>
public sealed record DeviceCommandEnded : IIntegrationEvent {
    /// <summary>The command, as <see cref="IDeviceCommands.SendAsync"/> answered it.</summary>
    public required Guid CommandId { get; init; }

    /// <summary>The device.</summary>
    public required string DeviceId { get; init; }

    /// <summary>The device's kind when the command was sent.</summary>
    public required string Kind { get; init; }

    /// <summary>The command's name.</summary>
    public required string Name { get; init; }

    /// <summary>How it ended.</summary>
    public required ClientCommandState State { get; init; }

    /// <summary>What the device answered.</summary>
    public JsonElement? Result { get; init; }

    /// <summary>Why it failed.</summary>
    public string? Error { get; init; }

    /// <summary>When.</summary>
    public required DateTimeOffset EndedAt { get; init; }
}

/// <summary>A declared command, as the generated registration of its module hands it over.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record DeviceCommandDescriptor {
    /// <summary>The name.</summary>
    public required string Name { get; init; }

    /// <summary>The kind of the devices that know it.</summary>
    public required string Kind { get; init; }

    /// <summary>The record that declares it.</summary>
    public required Type Type { get; init; }

    /// <summary>The type of the result a device brings back, or <see langword="null"/> when the command names none.</summary>
    public Type? ResultType { get; init; }

    /// <summary>How long it may wait until the device begins.</summary>
    public required TimeSpan Expires { get; init; }

    /// <summary>How long it may run.</summary>
    public required TimeSpan RunsFor { get; init; }

    /// <summary>Whether sending it cancels waiting ones of the same name.</summary>
    public bool Replace { get; init; }
}
