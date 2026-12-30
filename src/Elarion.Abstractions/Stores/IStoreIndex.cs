using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Abstractions.Stores;

/// <summary>
/// Which store holds a thing that arrives with nothing but its name (ADR-0327): a device signs in with its id, and a pairing code is
/// redeemed, before anybody knows a store. Registered by the package that brings the stores; a host with one database has none.
/// </summary>
/// <remarks>
/// It holds names and nothing else. Whoever owns a thing claims its name before it writes the thing, so a crash in between leaves a name
/// without a thing, which finds nothing, and never a thing nobody finds. Such a name stays with its store, which can use it again.
/// </remarks>
public interface IStoreIndex {
    /// <summary>
    /// Claims <paramref name="name"/> for the store of <paramref name="scope"/>, committed at once and apart from any unit of
    /// work; <see langword="false"/> when another store has it.
    /// </summary>
    /// <param name="scope">The services of a scope in the store.</param>
    /// <param name="name">The name, unique among all stores, at most 256 characters.</param>
    /// <param name="expiresAt">When the name is free again; <see langword="null"/> for never.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    ValueTask<bool> ClaimAsync(IServiceProvider scope, string name, DateTimeOffset? expiresAt = null,
        CancellationToken cancellationToken = default);

    /// <summary>Groups the names by the store that has them. A name no store has is in no group.</summary>
    /// <param name="names">The names.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    ValueTask<IReadOnlyList<StoreNames>> FindAsync(IReadOnlyCollection<string> names,
        CancellationToken cancellationToken = default);
}

/// <summary>The names one store has.</summary>
/// <param name="Store">The store's key.</param>
/// <param name="Scopes">Creates scopes in that store.</param>
/// <param name="IsOpen">Whether this node serves the store now. The scopes of one that is closed are refused.</param>
/// <param name="Names">The names.</param>
public sealed record StoreNames(string Store, IServiceScopeFactory Scopes, bool IsOpen, IReadOnlyList<string> Names);
