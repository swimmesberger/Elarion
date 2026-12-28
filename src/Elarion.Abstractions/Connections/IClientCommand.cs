namespace Elarion.Abstractions.Connections;

/// <summary>
/// The arguments of a client command that answers nothing but how it ended; the record that implements it is marked with
/// <see cref="ClientCommandAttribute"/>.
/// </summary>
public interface IClientCommand;

/// <summary>The arguments of a client command that is answered with a <typeparamref name="TResult"/>.</summary>
/// <typeparam name="TResult">The type of the result, read with <see cref="IClientCommands.GetResultAsync{TResult}"/>.</typeparam>
public interface IClientCommand<TResult> : IClientCommand;
