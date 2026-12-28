using System.Text.Json.Serialization;
using Elarion.Abstractions.Connections;

namespace Elarion.ClientCommands;

/// <summary>
/// The JSON contract of the event. A module's generated metadata has the events the module declares, not those of a package it
/// consumes, and a durable event bus writes both as JSON, under Native AOT too.
/// </summary>
[JsonSerializable(typeof(ClientCommandEnded))]
internal sealed partial class ClientCommandsJsonContext : JsonSerializerContext;
