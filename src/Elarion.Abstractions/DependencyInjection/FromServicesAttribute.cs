namespace Elarion.Abstractions.DependencyInjection;

/// <summary>
/// Marks a parameter as a service, on a method that generated code calls on an object which lives longer than the call: a
/// method of an <c>[Actor]</c> or one with <c>[NodeTimer]</c>. The service comes from a DI scope that ends with the call.
/// </summary>
/// <remarks>
/// <para>
/// This is how an actor and a singleton with a timer use a scoped service, such as <c>ISqlSession</c>, <c>IQueue&lt;T&gt;</c>
/// or <c>IDurableObjects</c>: in the constructor it would stay for as long as the object lives. A service with a key takes
/// <c>[FromKeyedServices]</c> instead of this attribute. A parameter with the default <see langword="null"/> is
/// <see langword="null"/> when the service is not registered.
/// </para>
/// <para>
/// <b>Actor</b> (ADR-0323): the generated facade leaves the parameter out, so a caller neither sees nor passes it. The scope
/// carries nothing of the caller: no transaction, no user and no tenant. A method that returns
/// <c>IAsyncEnumerable&lt;T&gt;</c> and the methods of <c>IActorLifecycle</c> cannot take one (<c>ELACT016</c>); they create
/// a scope with <c>IServiceScopeFactory</c>.
/// </para>
/// <para>
/// <b>Node timer</b> (ADR-0324): the scope is that of the run.
/// </para>
/// <para>
/// <c>Microsoft.AspNetCore.Mvc</c> has an attribute of the same name, and either works in these places. A file that imports
/// both namespaces has to write one of them out.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Parameter, Inherited = false, AllowMultiple = false)]
public sealed class FromServicesAttribute : Attribute;
