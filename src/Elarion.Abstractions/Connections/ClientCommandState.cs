using System.Text.Json.Serialization;

namespace Elarion.Abstractions.Connections;

/// <summary>What became of a client command.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ClientCommandState>))]
public enum ClientCommandState {
    /// <summary>It was not given to the client yet.</summary>
    Waiting = 0,

    /// <summary>It was given to the client, which said nothing yet.</summary>
    Sent = 1,

    /// <summary>The client said that it is doing it.</summary>
    Running = 2,

    /// <summary>The client did it.</summary>
    Succeeded = 3,

    /// <summary>The client could not do it.</summary>
    Failed = 4,

    /// <summary>
    /// It was not begun, or not finished, in time. A command that was sent may still have been done by a client that could not
    /// say so.
    /// </summary>
    Expired = 5,

    /// <summary>It was cancelled before it was sent.</summary>
    Cancelled = 6
}
