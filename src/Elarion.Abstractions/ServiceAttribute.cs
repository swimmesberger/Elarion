namespace Elarion.Abstractions;

/// <summary>
/// Marks a class for source-generated DI registration.
/// </summary>
/// <remarks>
/// If no explicit service types are supplied, directly implemented interfaces are used.
/// If there are no direct interfaces, the implementation type is registered as itself.
/// The generated registration uses <see cref="Scope"/> to choose the DI lifetime.
/// So a class that gains an interface stops being resolvable as itself; set <see cref="AsSelf"/> when callers inject
/// the class (<c>ELSG020</c> warns about a constructor that does).
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ServiceAttribute(params Type[] serviceTypes) : Attribute {
    /// <summary>
    /// Explicit service types to register.
    /// </summary>
    /// <remarks>
    /// When empty, the generator infers contracts from directly implemented interfaces. Base
    /// class interfaces are not treated as explicit contracts by this attribute.
    /// </remarks>
    public IReadOnlyList<Type> ServiceTypes { get; } = serviceTypes;

    /// <summary>
    /// Gets or sets the DI registration scope.
    /// </summary>
    public ServiceScope Scope { get; init; } = ServiceScope.Scoped;

    /// <summary>
    /// Also registers the implementation type itself, next to its contracts. Default <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// The implementation type is the one registration that creates the instance; every contract forwards to it, so
    /// resolving the class and an interface in one scope (or, for a singleton, in the application) returns the same
    /// instance. Applies to plain services; a <c>[FeatureVariant]</c>/<c>[ConfigurationVariant]</c> class is resolved
    /// through its contracts only and ignores it.
    /// </remarks>
    public bool AsSelf { get; init; }
}
