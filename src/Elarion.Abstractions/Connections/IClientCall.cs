namespace Elarion.Abstractions.Connections;

/// <summary>
/// The arguments of a client call that is answered with a <typeparamref name="TResult"/>; the record that implements it is
/// marked with <see cref="ClientCallAttribute"/>.
/// </summary>
/// <typeparam name="TResult">What the client answers; <see cref="Results.Unit"/> when it only says that it is done.</typeparam>
public interface IClientCall<TResult>;
