namespace Elarion.Abstractions.Connections;

/// <summary>
/// Declares a <b>client command</b>: something a client of a principal, such as a kiosk or an agent, is to do once, also when
/// it is away now. The type is a record that implements <see cref="IClientCommand"/> or <see cref="IClientCommand{TResult}"/>;
/// its properties are the arguments, and <see cref="IClientCommands.SendAsync"/> sends it.
/// </summary>
/// <remarks>
/// A command to a device of <c>Elarion.Devices</c> implements <c>IDeviceCommand&lt;TKind&gt;</c> instead and is sent with
/// <c>IDeviceCommands</c>; its name is unique for the kind.
/// A client gets its commands one at a time and may get one twice when a connection breaks, always with the same id. Arguments
/// and result are stored in the clear and sent as JSON, so neither is a place for a secret.
/// </remarks>
/// <example>
/// <code>
/// [ClientCommand("kiosk.update", Expires = "12h", RunsFor = "30m")]
/// public sealed record UpdateKiosk(string Version) : IClientCommand&lt;KioskUpdated&gt;;
/// </code>
/// </example>
/// <param name="name">
/// The name the client knows it by: 1 to 64 lowercase letters, digits, <c>-</c> and <c>.</c>, starting with a letter.
/// </param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ClientCommandAttribute(string name) : Attribute {
    /// <summary>The name the client knows it by.</summary>
    public string Name { get; } = name;

    /// <summary>
    /// How long it may wait until the client begins: a number with <c>s</c>, <c>m</c>, <c>h</c> or <c>d</c>, or invariant
    /// <see cref="TimeSpan"/> text, from five seconds to 30 days; two minutes unless set.
    /// </summary>
    public string? Expires { get; init; }

    /// <summary>
    /// How long it may take once the client said it is running, in the same form; ten minutes unless set. A client that never
    /// says so has <see cref="Expires"/> for both.
    /// </summary>
    public string? RunsFor { get; init; }

    /// <summary>Whether sending it cancels the waiting commands of the same name to that principal or device.</summary>
    public bool Replace { get; init; }
}
