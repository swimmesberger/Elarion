namespace Elarion.Abstractions.Connections;

/// <summary>
/// Declares a <b>client call</b>: a question the application asks one connected client, a device, a page or a machine on
/// TCP, and whose answer it waits for. The record is the question's arguments and implements
/// <see cref="IClientCall{TResult}"/>; <see cref="IClientCalls.CallAsync{TResult}"/> asks it.
/// </summary>
/// <example>
/// <code>
/// [ClientCall("mower.scan", Timeout = "15s")]
/// public sealed record ScanForMowers(int Seconds) : IClientCall&lt;FoundMowers&gt;;
/// </code>
/// </example>
/// <param name="name">
/// The name the client knows the call by: 1 to 64 lowercase letters, digits, <c>-</c> and <c>.</c>, starting with a letter,
/// and not with <c>device.</c> or <c>devices.</c>, which belong to the device protocol.
/// </param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ClientCallAttribute(string name) : Attribute {
    /// <summary>The name the client knows the call by.</summary>
    public string Name { get; } = name;

    /// <summary>
    /// How long the caller waits at most, every wait included: <c>"15s"</c> or <c>"00:00:15"</c>, from one to 60 seconds;
    /// ten seconds when it is not set. A caller can set another time with <see cref="ClientCallOptions.Timeout"/>.
    /// </summary>
    public string? Timeout { get; init; }
}
