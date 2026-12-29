namespace Elarion.Abstractions.ClientEvents;

/// <summary>
/// Declares that every node of the host publishes the events of this <see cref="IClientEvent"/> contract itself, each for its own
/// subscribers. An event then stays on the node that published it: it is not sent to the others, which have one of their own.
/// </summary>
/// <remarks>
/// Use it for live values that each node reads from the same source, such as the prices of a feed: sent to all nodes, each value
/// would reach every browser once per node. Without this attribute an event goes to every node of a host with
/// <c>Elarion:SeveralNodes</c>, which is right for whatever one node does and the others only hear of. On a host of one node it
/// changes nothing. The imperative equivalent is <c>PublishedOnEveryNode()</c> on the topic's options in
/// <c>AddElarionClientEvents</c>.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class PublishedOnEveryNodeAttribute : Attribute;
