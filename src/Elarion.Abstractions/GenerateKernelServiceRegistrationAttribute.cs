namespace Elarion.Abstractions;

/// <summary>
/// Declares that the annotated partial method registers every <em>kernel service</em> of this assembly: every
/// <see cref="ServiceAttribute">[Service]</see> class whose namespace lies under no <c>[AppModule]</c>. The generator
/// fills in the method body; the host authors, names and places the declaration:
/// <code>
/// public static partial class KernelServices {
///     [GenerateKernelServiceRegistration]
///     public static partial IServiceCollection AddKernelServices(this IServiceCollection services);
/// }
///
/// // host composition root:
/// services.AddKernelServices();
/// </code>
/// </summary>
/// <remarks>
/// <para>
/// A <c>[Service]</c> inside a module is registered by that module, gated on <c>Modules:{Name}:Enabled</c>. A
/// <c>[Service]</c> under no module belongs to no module, so no module registers it: this method does, with the
/// scope, the contracts and the hosted-service handling the <c>[Service]</c> declares, exactly as a module would.
/// No bootstrapper invokes the method and no configuration gates it; the host calls it once from its composition
/// root. A service inside a module is never part of it, so nothing is registered twice.
/// </para>
/// <para>
/// The method must be a <c>static partial</c> extension method with the signature
/// <c>static partial IServiceCollection Name(this IServiceCollection services)</c> on a non-generic static partial
/// class, and one assembly declares at most one. Discovery is compilation-local: the kernel services of a referenced
/// assembly are registered by that assembly's own method. An assembly with kernel services and no such method gets
/// the warning <c>ELSG021</c> for each of them.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class GenerateKernelServiceRegistrationAttribute : Attribute;
