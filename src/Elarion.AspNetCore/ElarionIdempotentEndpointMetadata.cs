namespace Elarion.AspNetCore;

/// <summary>
/// Inert endpoint metadata attached by <c>Elarion.Generators.AppModuleDiscoveryGenerator</c> to a generated
/// <c>[HttpEndpoint]</c> whose handler is <c>[Idempotent]</c>. It carries no behavior: the HTTP idempotency
/// enforcement is the <c>IdempotencyDecorator</c> in the handler pipeline (fed the key by
/// <c>UseElarionIdempotencyKey</c>). The marker exists so <c>Elarion.AspNetCore.OpenApi</c> can advertise the
/// <c>Idempotency-Key</c> header and the <c>x-elarion-idempotent</c> extension on the operation without the
/// generator taking an OpenAPI dependency — a host without the OpenAPI package simply ignores it.
/// </summary>
/// <remarks>
/// The OpenAPI operation transformer detects the marker via
/// <c>context.Description.ActionDescriptor.EndpointMetadata.OfType&lt;…&gt;()</c>.
/// </remarks>
public sealed class ElarionIdempotentEndpointMetadata {
    /// <summary>
    /// The shared marker of a route that names no request type, as each route of the operation wire: its key is documented
    /// as optional.
    /// </summary>
    public static readonly ElarionIdempotentEndpointMetadata Instance = new();

    private ElarionIdempotentEndpointMetadata() {
    }

    /// <summary>Creates the marker of a route that serves the handler of <paramref name="requestType"/>.</summary>
    /// <param name="requestType">The handler's request type.</param>
    public ElarionIdempotentEndpointMetadata(Type requestType) {
        ArgumentNullException.ThrowIfNull(requestType);
        RequestType = requestType;
    }

    /// <summary>
    /// The request type of the handler the route serves, by which the document of an HTTP API finds out whether the handler
    /// refuses a call without a key; <see langword="null"/> for <see cref="Instance"/>.
    /// </summary>
    public Type? RequestType { get; }
}
