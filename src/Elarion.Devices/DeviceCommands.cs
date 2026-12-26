using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Abstractions;
using Elarion.Abstractions.Messaging;

namespace Elarion.Devices;

/// <summary>
/// Declares something a device can be told to do once. The type is a record that implements
/// <see cref="IDeviceCommand{TKind}"/> or <see cref="IDeviceCommand{TKind, TResult}"/>; its properties are the arguments.
/// </summary>
/// <remarks>
/// A device gets its commands one at a time and may get one twice when a connection breaks, always with the same id. The
/// arguments are stored in the clear and sent as JSON, so a secret belongs in the configuration instead (ADR-0280).
/// </remarks>
/// <example>
/// <code>
/// [DeviceCommand("valve.open", Expires = "2m")]
/// public sealed record OpenValve(int Seconds) : IDeviceCommand&lt;Valve, ValveOpened&gt;;
/// </code>
/// </example>
/// <param name="name">
/// The name the device knows it by: 1 to 64 lowercase letters, digits, <c>-</c> and <c>.</c>, starting with a letter. One kind
/// has it once.
/// </param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DeviceCommandAttribute(string name) : Attribute {
    /// <summary>The name.</summary>
    public string Name { get; } = name;

    /// <summary>
    /// How long it may wait until the device begins: a number with <c>s</c>, <c>m</c>, <c>h</c> or <c>d</c>, or invariant
    /// <see cref="TimeSpan"/> text, from five seconds to 30 days; two minutes unless set. A valve that was off must not open
    /// tomorrow.
    /// </summary>
    public string? Expires { get; init; }

    /// <summary>
    /// How long it may take once the device said it is running, in the same form; ten minutes unless set. A device that never
    /// says so has <see cref="Expires"/> for both.
    /// </summary>
    public string? RunsFor { get; init; }

    /// <summary>Whether sending it cancels the device's waiting commands of the same name.</summary>
    public bool Replace { get; init; }
}

/// <summary>A command to a device; implement <see cref="IDeviceCommand{TKind}"/> or <see cref="IDeviceCommand{TKind, TResult}"/>.</summary>
public interface IDeviceCommand;

/// <summary>A command to devices of one kind, without a result.</summary>
/// <typeparam name="TKind">The class that declares the kind.</typeparam>
public interface IDeviceCommand<TKind> : IDeviceCommand where TKind : class;

/// <summary>A command to devices of one kind that answers something.</summary>
/// <typeparam name="TKind">The class that declares the kind.</typeparam>
/// <typeparam name="TResult">The type of the result, read with <see cref="IDeviceCommands.GetResultAsync{TResult}"/>.</typeparam>
public interface IDeviceCommand<TKind, TResult> : IDeviceCommand<TKind> where TKind : class;

/// <summary>The limits of device commands.</summary>
public static class DeviceCommandLimits {
    /// <summary>How many commands of one device can be open at a time.</summary>
    public const int MaxOpen = 100;

    /// <summary>The largest arguments and the largest result as JSON, in bytes each.</summary>
    public const int MaxBytes = 16 * 1024;

    /// <summary>The longest error of a command.</summary>
    public const int MaxErrorLength = 500;

    /// <summary>The shortest time a command may expire after.</summary>
    public static readonly TimeSpan ShortestExpiry = TimeSpan.FromSeconds(5);

    /// <summary>The longest time a command may expire after, and may run.</summary>
    public static readonly TimeSpan LongestExpiry = TimeSpan.FromDays(30);
}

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
    /// <see cref="DeviceCommandLimits.MaxOpen"/> of its commands are open.
    /// </returns>
    /// <exception cref="ArgumentException">The arguments are larger than <see cref="DeviceCommandLimits.MaxBytes"/>.</exception>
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
    ValueTask<DeviceCommandPage> ListAsync(string deviceId, DeviceCommandQuery? query = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels a command that was not sent yet; fails with <c>device.command_not_found</c>, or with <c>device.command_sent</c>
    /// for any other.
    /// </summary>
    ValueTask<Result<SentDeviceCommand>> CancelAsync(Guid commandId, CancellationToken cancellationToken = default);
}

/// <summary>What one call of <see cref="IDeviceCommands.SendAsync"/> says differently from the declaration.</summary>
public sealed record DeviceCommandOptions {
    /// <summary>Instead of <see cref="DeviceCommandAttribute.Expires"/>.</summary>
    public TimeSpan? Expires { get; init; }
}

/// <summary>What became of a device command.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeviceCommandState>))]
public enum DeviceCommandState {
    /// <summary>It was not sent yet.</summary>
    Waiting = 0,

    /// <summary>It was sent, and the device said nothing yet.</summary>
    Sent = 1,

    /// <summary>The device said that it is doing it.</summary>
    Running = 2,

    /// <summary>The device did it.</summary>
    Succeeded = 3,

    /// <summary>The device could not do it.</summary>
    Failed = 4,

    /// <summary>
    /// It was not begun, or not finished, in time. A command that was sent may still have been done by a device that could not
    /// say so.
    /// </summary>
    Expired = 5,

    /// <summary>It was cancelled before it was sent.</summary>
    Cancelled = 6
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
    public required DeviceCommandState State { get; init; }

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

/// <summary>Which commands of a device to read.</summary>
public sealed record DeviceCommandQuery {
    /// <summary>The largest <see cref="Limit"/>.</summary>
    public const int MaxLimit = 500;

    /// <summary>The <see cref="DeviceCommandPage.Next"/> of the page before.</summary>
    public long? Before { get; init; }

    /// <summary>How many commands a page has.</summary>
    public int Limit { get; init; } = 50;
}

/// <summary>A page of the commands of a device, the newest first.</summary>
public sealed record DeviceCommandPage {
    /// <summary>The commands.</summary>
    public required IReadOnlyList<SentDeviceCommand> Items { get; init; }

    /// <summary>The <see cref="DeviceCommandQuery.Before"/> of the next page; null on the last one.</summary>
    public long? Next { get; init; }
}

/// <summary>What a device says about a command it got (<see cref="DeviceReport.Command"/>).</summary>
public sealed record DeviceCommandReport {
    /// <summary>The command's id.</summary>
    public required Guid Id { get; init; }

    /// <summary>
    /// <see cref="DeviceCommandState.Running"/>, <see cref="DeviceCommandState.Succeeded"/> or
    /// <see cref="DeviceCommandState.Failed"/>.
    /// </summary>
    public required DeviceCommandState State { get; init; }

    /// <summary>Its result, any JSON of at most <see cref="DeviceCommandLimits.MaxBytes"/>, for one that succeeded.</summary>
    public JsonElement? Result { get; init; }

    /// <summary>Why it failed, at most <see cref="DeviceCommandLimits.MaxErrorLength"/> characters.</summary>
    public string? Error { get; init; }
}

/// <summary>
/// A command to a device ended (spec 0121): published once, in the transaction that notes the end, and consumed in the tenant of
/// the device.
/// </summary>
/// <example>
/// <code>
/// [ConsumeEvent]
/// public async ValueTask HandleAsync(DeviceCommandEnded e, CancellationToken ct) {
///     if (e is { Name: "valve.open", State: DeviceCommandState.Expired }) { … }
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
    public required DeviceCommandState State { get; init; }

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

    /// <summary>How long it may wait until the device begins.</summary>
    public required TimeSpan Expires { get; init; }

    /// <summary>How long it may run.</summary>
    public required TimeSpan RunsFor { get; init; }

    /// <summary>Whether sending it cancels waiting ones of the same name.</summary>
    public bool Replace { get; init; }
}
