using Elarion.Abstractions.Modules;

namespace Elarion.Modules;

/// <summary>
/// An async sequence a module contract returns, read as the module code of the implementation that returned it
/// (<see cref="ModuleCode"/>, ADR-0172). The generated contract forwarder wraps an <see cref="IAsyncEnumerable{T}"/> in it,
/// because the body of an async iterator runs on each <see cref="IAsyncEnumerator{T}.MoveNextAsync"/>, after the call
/// through the contract has returned; every step enters the implementation's module code for as long as it runs and
/// leaves it before the caller sees the element.
/// </summary>
/// <remarks>
/// Like the forwarder itself it uses no <c>async</c> state machine: entering the module code before the inner step
/// starts is enough for every continuation of that step to carry it.
/// </remarks>
/// <typeparam name="T">The element type.</typeparam>
/// <param name="inner">The sequence the implementation returned.</param>
/// <param name="code">The implementation, whose module the sequence is read as.</param>
public sealed class ModuleCodeAsyncEnumerable<T>(IAsyncEnumerable<T> inner, Type code) : IAsyncEnumerable<T> {
    /// <inheritdoc />
    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default) {
        using var scope = ModuleCode.Enter(code);
        return new Enumerator(inner.GetAsyncEnumerator(cancellationToken), code);
    }

    private sealed class Enumerator(IAsyncEnumerator<T> inner, Type code) : IAsyncEnumerator<T> {
        public T Current => inner.Current;

        public ValueTask<bool> MoveNextAsync() {
            using var scope = ModuleCode.Enter(code);
            return inner.MoveNextAsync();
        }

        public ValueTask DisposeAsync() {
            using var scope = ModuleCode.Enter(code);
            return inner.DisposeAsync();
        }
    }
}
