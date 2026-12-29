using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.DurableObjects;

/// <summary>
/// Finds a durable object by its key (spec 0074): the handle answered calls the object through the interface the build
/// writes for its class. A scoped service; a handler takes it in its constructor.
/// </summary>
/// <remarks>
/// <para>
/// <c>Get</c> touches no database: an object exists for every key, with an empty state until a call saves one. Each call
/// through the handle is a turn of the object, in the caller's transaction when one is open and in a transaction of its
/// own otherwise; the object belongs to the caller's tenant (FR-005).
/// </para>
/// <para>
/// The key's type is the one the class declares in its <see cref="IDurableObjectContext{TKey,TState}"/>: a
/// <see cref="string"/>, a <see cref="Guid"/>, or an integral value, which is passed as a <see cref="long"/>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var outcome = await objects.Get&lt;IPairing&gt;(command.DeviceId).RedeemAsync(command.Code, ct);
/// </code>
/// </example>
[UsesCapability(ElarionCapability.DurableObjects)]
public interface IDurableObjects {
    /// <summary>The handle of the object of <typeparamref name="TInterface"/> with the text key <paramref name="key"/>.</summary>
    /// <exception cref="InvalidOperationException">
    /// No composed durable object has the interface, or its key is no <see cref="string"/>.
    /// </exception>
    TInterface Get<TInterface>(string key) where TInterface : class;

    /// <summary>The handle of the object of <typeparamref name="TInterface"/> with the key <paramref name="key"/>.</summary>
    /// <exception cref="InvalidOperationException">
    /// No composed durable object has the interface, or its key is no <see cref="Guid"/>.
    /// </exception>
    TInterface Get<TInterface>(Guid key) where TInterface : class;

    /// <summary>The handle of the object of <typeparamref name="TInterface"/> with the integral key <paramref name="key"/>.</summary>
    /// <exception cref="InvalidOperationException">
    /// No composed durable object has the interface, or its key is not integral.
    /// </exception>
    /// <exception cref="OverflowException">The key does not fit the integral type the class declares.</exception>
    TInterface Get<TInterface>(long key) where TInterface : class;
}
