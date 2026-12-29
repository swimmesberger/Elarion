using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.DurableObjects;

/// <summary>
/// The seam a generated handle calls (spec 0074): runs one method of one object as a turn, with the object locked, its
/// state loaded, and what the method changed saved or undone. Implemented by the durable object runtime of the caller's
/// scope; application code calls an object through its handle, never through this interface.
/// </summary>
/// <example>
/// The method of a handle, as the build writes it:
/// <code>
/// public ValueTask&lt;Result&lt;Outcome&gt;&gt; RedeemAsync(string code, CancellationToken ct) =>
///     calls.CallAsync(Descriptor, RedeemMethod, key, code,
///         static (instance, code, ct) => ((Pairing)instance).RedeemAsync(code, ct), ct);
/// </code>
/// </example>
[UsesCapability(ElarionCapability.DurableObjects)]
public interface IDurableObjectCalls {
    /// <summary>
    /// Calls <paramref name="method"/> of the object of <paramref name="descriptor"/> with <paramref name="key"/>:
    /// <paramref name="invoke"/> receives the instance created for the call, the arguments and the token.
    /// </summary>
    /// <typeparam name="TKey">The object's key type.</typeparam>
    /// <typeparam name="TState">The object's state type.</typeparam>
    /// <typeparam name="TArgs">The arguments, one value or a tuple of them.</typeparam>
    /// <typeparam name="TResult">The method's answer: a <c>Result</c> or <c>Result&lt;T&gt;</c>.</typeparam>
    /// <param name="descriptor">The object's class.</param>
    /// <param name="method">The method, one of <see cref="DurableObjectDescriptor.Methods"/>.</param>
    /// <param name="key">The object's key.</param>
    /// <param name="args">The arguments of the call.</param>
    /// <param name="invoke">Calls the method on the instance.</param>
    /// <param name="ct">The caller's token.</param>
    /// <returns>
    /// The method's answer; <c>concurrency.locked</c> when the object stayed busy longer than the lock timeout (FR-011).
    /// </returns>
    ValueTask<TResult> CallAsync<TKey, TState, TArgs, TResult>(
        DurableObjectDescriptor<TKey, TState> descriptor,
        DurableObjectMethod method,
        TKey key,
        TArgs args,
        Func<object, TArgs, CancellationToken, ValueTask<TResult>> invoke,
        CancellationToken ct)
        where TKey : notnull
        where TState : class;
}
