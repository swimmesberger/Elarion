using System.Text.Json;

namespace Elarion.Abstractions.Caching;

/// <summary>
/// How one <c>[Cacheable]</c> handler is cached. Generated for each of them.
/// </summary>
/// <typeparam name="TRequest">The handler's request.</typeparam>
/// <typeparam name="TResponse">The handler's response.</typeparam>
public interface IHandlerCachePolicy<in TRequest, TResponse> {
    /// <summary>
    /// Stable prefix identifying the handler and generated key version.
    /// </summary>
    string KeyPrefix { get; }

    /// <summary>How long a result is answered at most, counted from the start of the handler that computed it.</summary>
    TimeSpan Expiration { get; }

    /// <summary>Logical scope for keys and tags created by this policy.</summary>
    HandlerCacheScope Scope { get; }

    /// <summary>
    /// The tags a result is kept under. A command evicts it with one of them (<see cref="IHandlerCacheInvalidationPolicy.Tags"/>).
    /// </summary>
    IReadOnlyList<string> Tags { get; }

    /// <summary>
    /// Creates the request-specific key suffix, which a generated policy builds from the request's properties with
    /// <see cref="HandlerCacheKey"/>.
    /// </summary>
    string CreateKey(TRequest request);

    /// <summary>The successful response as what is kept: UTF-8 bytes of JSON in a generated policy.</summary>
    byte[] Serialize(TResponse response, JsonSerializerOptions options);

    /// <summary>The response from what <see cref="Serialize"/> returned.</summary>
    TResponse Deserialize(ReadOnlySpan<byte> payload, JsonSerializerOptions options);
}

/// <summary>
/// Describes the logical cache tags invalidated by one generated handler policy.
/// </summary>
public interface IHandlerCacheInvalidationPolicy {
    /// <summary>Logical scope for tags invalidated by this policy.</summary>
    HandlerCacheScope Scope { get; }

    /// <summary>Logical tags invalidated by this policy.</summary>
    IReadOnlyList<string> Tags { get; }

    /// <summary>
    /// Whether nobody declared this eviction: it is the one every command has for the resources it writes (ADR-0141). When no query
    /// of the host is cached under them, an implementation need not make the command wait for it.
    /// </summary>
    bool IsDefault => false;
}
