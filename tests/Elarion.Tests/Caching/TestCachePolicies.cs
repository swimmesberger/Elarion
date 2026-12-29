using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;

namespace Elarion.Tests.Caching;

/// <summary>What a request is cached under, as the policy the build writes for a <c>[Cacheable]</c> handler.</summary>
internal class TestCachePolicy<TRequest, TResponse>(string keyPrefix, HandlerCacheScope scope, params string[] tags)
    : IHandlerCachePolicy<TRequest, TResponse> where TRequest : notnull {
    public string KeyPrefix => keyPrefix;

    public TimeSpan Expiration { get; init; } = TimeSpan.FromMinutes(1);

    public HandlerCacheScope Scope => scope;

    public IReadOnlyList<string> Tags => tags;

    public string CreateKey(TRequest request) {
        return request.ToString()!;
    }

    public virtual byte[] Serialize(TResponse response, JsonSerializerOptions options) {
        return JsonSerializer.SerializeToUtf8Bytes(response, options);
    }

    public virtual TResponse Deserialize(ReadOnlySpan<byte> payload, JsonSerializerOptions options) {
        return JsonSerializer.Deserialize<TResponse>(payload, options)!;
    }
}

/// <summary>The same for a handler that answers a <see cref="Result{T}"/>, of which only the value is kept.</summary>
internal sealed class TestResultCachePolicy<TRequest, T>(string keyPrefix, HandlerCacheScope scope, params string[] tags)
    : TestCachePolicy<TRequest, Result<T>>(keyPrefix, scope, tags) where TRequest : notnull {
    public override byte[] Serialize(Result<T> response, JsonSerializerOptions options) {
        return JsonSerializer.SerializeToUtf8Bytes(response.Value, options);
    }

    public override Result<T> Deserialize(ReadOnlySpan<byte> payload, JsonSerializerOptions options) {
        return JsonSerializer.Deserialize<T>(payload, options)!;
    }
}

/// <summary>What a command evicts.</summary>
internal sealed class TestEviction(HandlerCacheScope scope, params string[] tags) : IHandlerCacheInvalidationPolicy {
    public HandlerCacheScope Scope => scope;

    public IReadOnlyList<string> Tags => tags;

    public bool IsDefault { get; init; }
}
