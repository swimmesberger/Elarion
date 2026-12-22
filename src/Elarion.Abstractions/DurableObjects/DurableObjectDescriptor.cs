using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Elarion.Abstractions.DurableObjects;

/// <summary>
/// A composed durable object class (spec 0074): what the build registers for a class marked
/// <see cref="DurableObjectAttribute"/>, as a singleton of this type, so the runtime finds, creates, stores and calls its
/// objects without reflection. The build writes the generic <see cref="DurableObjectDescriptor{TKey,TState}"/>.
/// </summary>
public abstract class DurableObjectDescriptor {
    /// <summary>The stored name, from <see cref="DurableObjectAttribute.Name"/>.</summary>
    public required string Name { get; init; }

    /// <summary>The module that declares the class: its name, as the module's jobs carry it.</summary>
    public required string Module { get; init; }

    /// <summary>The class marked <see cref="DurableObjectAttribute"/>.</summary>
    public required Type ObjectType { get; init; }

    /// <summary>The interface the build writes for the class, which <see cref="IDurableObjects"/> hands out.</summary>
    public required Type InterfaceType { get; init; }

    /// <summary>Whether the class implements <see cref="IDurableAlarm"/>, so its objects may set an alarm.</summary>
    public bool HasAlarm { get; init; }

    /// <summary>The public methods of the class, in declaration order, except <see cref="IDurableAlarm.OnAlarmAsync"/>.</summary>
    public required IReadOnlyList<DurableObjectMethod> Methods { get; init; }

    /// <summary>The key type the class declares.</summary>
    public abstract Type KeyType { get; }

    /// <summary>The state type the class declares.</summary>
    public abstract Type StateType { get; }

    /// <summary>Calls the visitor with the descriptor's key and state types.</summary>
    public abstract TResult Accept<TResult>(IDurableObjectDescriptorVisitor<TResult> visitor);
}

/// <summary>
/// A composed durable object class with its key and state types (spec 0074); see <see cref="DurableObjectDescriptor"/>.
/// </summary>
/// <typeparam name="TKey">The key: a <see cref="string"/>, a <see cref="Guid"/> or an integral value.</typeparam>
/// <typeparam name="TState">The state, a class stored as JSON.</typeparam>
/// <example>
/// What the build registers for a class <c>Pairing</c>:
/// <code>
/// public static readonly DurableObjectDescriptor&lt;Guid, Pairing.Pending&gt; Descriptor = new() {
///     Name = "devices.pairing",
///     Module = "Devices",
///     ObjectType = typeof(Pairing),
///     InterfaceType = typeof(IPairing),
///     HasAlarm = true,
///     Methods = [new DurableObjectMethod("StartAsync"), new DurableObjectMethod("ExpiresAtAsync") { ReadsOnly = true }],
///     Create = static (services, context) => new Pairing(context, services.GetRequiredService&lt;IJobs&gt;()),
///     StateJson = static options => (JsonTypeInfo&lt;Pairing.Pending&gt;)options.GetTypeInfo(typeof(Pairing.Pending)),
///     CreateHandle = static (calls, key) => new PairingHandle(calls, key)
/// };
/// </code>
/// </example>
public sealed class DurableObjectDescriptor<TKey, TState> : DurableObjectDescriptor
    where TKey : notnull
    where TState : class {
    /// <summary>
    /// Creates the instance that serves one call, from the caller's scope, with the call's context.
    /// </summary>
    public required Func<IServiceProvider, IDurableObjectContext<TKey, TState>, object> Create { get; init; }

    /// <summary>
    /// The JSON metadata of the state, from the canonical options (the module's generated JSON context describes it).
    /// </summary>
    public required Func<JsonSerializerOptions, JsonTypeInfo<TState>> StateJson { get; init; }

    /// <summary>Creates the handle of the object with a key, which calls it through the scope's calls.</summary>
    public required Func<IDurableObjectCalls, TKey, object> CreateHandle { get; init; }

    /// <inheritdoc />
    public override Type KeyType => typeof(TKey);

    /// <inheritdoc />
    public override Type StateType => typeof(TState);

    /// <inheritdoc />
    public override TResult Accept<TResult>(IDurableObjectDescriptorVisitor<TResult> visitor) {
        ArgumentNullException.ThrowIfNull(visitor);
        return visitor.Visit(this);
    }
}

/// <summary>A public method of a durable object class (spec 0074).</summary>
/// <param name="Name">The method's name.</param>
public sealed record DurableObjectMethod(string Name) {
    /// <summary>Whether the method is marked <see cref="ReadsOnlyAttribute"/>.</summary>
    public bool ReadsOnly { get; init; }
}

/// <summary>Code that needs a descriptor's key and state types as type arguments.</summary>
/// <typeparam name="TResult">What the visit answers.</typeparam>
public interface IDurableObjectDescriptorVisitor<out TResult> {
    /// <summary>Visits <paramref name="descriptor"/>.</summary>
    TResult Visit<TKey, TState>(DurableObjectDescriptor<TKey, TState> descriptor)
        where TKey : notnull
        where TState : class;
}
