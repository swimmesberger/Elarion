namespace Elarion.Abstractions.Pipeline;

/// <summary>
/// Makes a generic decorator an application decorator: the generator attaches it, in <paramref name="slot"/>, to every
/// handler in its scope whose request and response satisfy its generic constraints and for which its optional
/// <c>public static bool AppliesTo(HandlerMetadata handler)</c> returns <see langword="true"/> (ADR-0146).
/// </summary>
/// <remarks>
/// <para>
/// The decorator is a class with two type parameters that implements <see cref="IHandler{TRequest,TResponse}"/> and
/// takes the inner handler as a constructor parameter; its other constructor parameters are resolved from the
/// container, and a <see cref="HandlerMetadata"/> parameter receives the concrete handler's metadata. A decorator that
/// implements <see cref="IStreamHandler{TRequest,TItem}"/> instead wraps the stream handlers of its scope.
/// </para>
/// <para>
/// <b>Scope.</b> A decorator in a module's namespace (or in a module part) wraps the handlers of that module; any
/// other wraps every handler of its assembly. With <see cref="HostWide"/> it wraps every handler the host composes,
/// those of referenced assemblies included: the host's generated bootstrapper constructs it for any request and
/// response type, so it may not carry generic constraints and narrows itself with <c>AppliesTo</c> only.
/// </para>
/// <para>
/// <b>Order.</b> Within a slot, decorators run by <see cref="Order"/>, the lowest outermost, then by full type name;
/// host-wide decorators run outside the assembly's own.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [HandlerDecorator(PipelineSlot.Outer)]
/// public sealed class LoggingDecorator&lt;TRequest, TResponse&gt;(
///     IHandler&lt;TRequest, TResponse&gt; inner,
///     ILogger&lt;LoggingDecorator&lt;TRequest, TResponse&gt;&gt; logger) : IHandler&lt;TRequest, TResponse&gt; { … }
/// </code>
/// </example>
/// <param name="slot">Where in the handler pipeline the decorator runs.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class HandlerDecoratorAttribute(PipelineSlot slot) : Attribute {
    /// <summary>Where in the handler pipeline the decorator runs.</summary>
    public PipelineSlot Slot { get; } = slot;

    /// <summary>The position within the slot: the lowest runs outermost. Ties are ordered by full type name.</summary>
    public int Order { get; init; }

    /// <summary>
    /// Wraps the handlers of every assembly the host composes, not only those of the declaring assembly. Only the
    /// host's assembly (the one with the generated bootstrapper) declares one.
    /// </summary>
    public bool HostWide { get; init; }
}
