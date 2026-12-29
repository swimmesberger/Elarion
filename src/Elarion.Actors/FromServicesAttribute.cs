namespace Elarion.Actors;

/// <summary>
/// Marks a parameter of an <c>[Actor]</c> method as a service. The generated facade leaves it out, so a caller neither sees
/// nor passes it, and each call gets it from a DI scope of its own that ends before the call answers.
/// </summary>
/// <remarks>
/// <para>
/// This is how an actor uses a scoped service, such as <c>IDurableObjects</c>, <c>IQueue&lt;T&gt;</c> or <c>ISqlSession</c>
/// (ADR-0323): in the constructor it would stay with the actor until it passivates. A service with a key takes
/// <c>[FromKeyedServices]</c> instead of this attribute. A parameter with the default <see langword="null"/> is
/// <see langword="null"/> when the service is not registered.
/// </para>
/// <para>
/// The scope carries nothing of the caller: no transaction, no user and no tenant. A method that returns
/// <c>IAsyncEnumerable&lt;T&gt;</c> and the methods of <see cref="IActorLifecycle"/> cannot take one (<c>ELACT016</c>); they
/// create a scope with <c>IServiceScopeFactory</c>.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Parameter, Inherited = false, AllowMultiple = false)]
public sealed class FromServicesAttribute : Attribute;
