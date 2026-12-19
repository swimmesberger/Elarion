namespace Elarion.Abstractions.DurableObjects;

/// <summary>
/// Makes this class a durable object (spec 0074, ADR-0231): an object of the application, found by its name and a key,
/// whose public methods run one at a time across all nodes and take effect as a whole or not at all. Its state is kept in
/// the database between calls, and it may set one alarm that calls it back at a time (<see cref="IDurableAlarm"/>).
/// </summary>
/// <remarks>
/// <para>
/// The class takes an <see cref="IDurableObjectContext{TKey,TState}"/> in its one public constructor, with the services it
/// needs. A new instance is created for every call from the caller's scope, so a field keeps nothing between calls: what
/// the object remembers is its <see cref="IDurableObjectContext{TKey,TState}.State"/>.
/// </para>
/// <para>
/// The name is what the store keeps with each object, so it is a stored contract that never changes. A handler reaches the
/// object through <see cref="IDurableObjects.Get{TInterface}(string)"/> and the interface the build writes for it.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [DurableObject("devices.pairing")]
/// public sealed class Pairing(IDurableObjectContext&lt;Guid, Pairing.Pending&gt; self) {
///     public sealed record Pending(string Code, int WrongAttempts);
///
///     public ValueTask&lt;Result&gt; StartAsync(string code, CancellationToken ct) {
///         self.State = new Pending(code, WrongAttempts: 0);
///         return new(Result.Success());
///     }
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class DurableObjectAttribute : Attribute {
    /// <summary>Makes the class a durable object stored under <paramref name="name"/>.</summary>
    /// <param name="name">The stored name, for example <c>devices.pairing</c>; it never changes.</param>
    public DurableObjectAttribute(string name) {
        Name = name;
    }

    /// <summary>The stored name of the object's class.</summary>
    public string Name { get; }
}
