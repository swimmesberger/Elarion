using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Abstractions.Stores;

/// <summary>
/// Says which store a scope is in (ADR-0327), for what is shared outside a store and must not mix two of them: cached results, the
/// audience of a live update, the commands of a client. Scoped. A host with one database registers none, and every scope is in its
/// one store.
/// </summary>
/// <remarks>
/// <c>Elarion.Tenancy</c> answers it for a store per tenant. An application that keeps the rows of its customers apart itself, in
/// tables they share, registers an answer of its own: with <see cref="StoreScope.Of"/> per customer the framework never serves one the
/// cached result or the live update of another.
/// </remarks>
/// <example>
/// <code>
/// // Shared tables of the application's own, with a filter of its own on every query:
/// internal sealed class CustomerStore(ICurrentUser user) : IScopeStore {
///     public StoreScope Current =&gt;
///         user.GetClaimValues("customer").ToArray() is [var customer] ? StoreScope.Of(customer) : StoreScope.None;
/// }
///
/// services.AddScoped&lt;IScopeStore, CustomerStore&gt;();
/// </code>
/// </example>
public interface IScopeStore {
    /// <summary>
    /// The store the scope is in now. It is asked at each use, because a scope may learn it after it was created (the caller is known
    /// only then), so the answer is cheap.
    /// </summary>
    StoreScope Current { get; }

    /// <summary>
    /// Whether the scope's caller works for the whole application and not for one of its stores, also where they named the store the
    /// scope is in. It is for a decision about something that belongs to all stores, such as which service account becomes an agent of this
    /// one; it allows no operation by itself. <see langword="false"/> while nobody is signed in, and unless the implementation knows it.
    /// </summary>
    bool CallerWorksForAllStores => false;
}

/// <summary>Which of its forms a <see cref="StoreScope"/> has.</summary>
public enum StoreScopeKind {
    /// <summary>The scope is in no store yet, or in none that can be named. Whoever asks shares nothing.</summary>
    None = 0,

    /// <summary>The host has one store, and every scope is in it.</summary>
    Only,

    /// <summary>The application's own store, in a host with several.</summary>
    Own,

    /// <summary>One of several stores, named by its <see cref="StoreScope.Key"/>.</summary>
    Keyed
}

/// <summary>
/// The store a scope is in (ADR-0327). The <see langword="default"/> is <see cref="None"/>, which shares nothing: a common entry for
/// "no store" could be filled by one and read by another.
/// </summary>
public readonly record struct StoreScope {
    private StoreScope(StoreScopeKind kind, string? key) {
        Kind = kind;
        Key = key;
    }

    /// <summary>The form.</summary>
    public StoreScopeKind Kind { get; }

    /// <summary>
    /// The key of a <see cref="StoreScopeKind.Keyed"/> store, <see langword="null"/> for any other form. It is the same on every node and
    /// compared ordinally.
    /// </summary>
    public string? Key { get; }

    /// <summary>In no store yet.</summary>
    public static StoreScope None => default;

    /// <summary>In the host's one store.</summary>
    public static StoreScope Only { get; } = new(StoreScopeKind.Only, null);

    /// <summary>In the application's own store.</summary>
    public static StoreScope Own { get; } = new(StoreScopeKind.Own, null);

    /// <summary>In the store named <paramref name="key"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty or whitespace.</exception>
    public static StoreScope Of(string key) {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return new StoreScope(StoreScopeKind.Keyed, key);
    }

    /// <summary>The store the scope of <paramref name="services"/> is in: <see cref="Only"/> without an <see cref="IScopeStore"/>.</summary>
    public static StoreScope In(IServiceProvider services) {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetService<IScopeStore>()?.Current ?? Only;
    }

    /// <summary>
    /// The scopes of this store, for work that goes on outside the scope it was asked for in: a consumer of an event, a check of a
    /// sign-in. Without several stores, and for <see cref="None"/>, they are the application's own scopes.
    /// </summary>
    public IServiceScopeFactory ScopesOf(IServiceProvider services) {
        ArgumentNullException.ThrowIfNull(services);
        var stores = Kind is StoreScopeKind.Own or StoreScopeKind.Keyed ? services.GetService<IStoreLoop>() : null;
        if (stores is null) return services.GetRequiredService<IServiceScopeFactory>();

        return Kind == StoreScopeKind.Own ? stores.OwnStore : stores.Store(Key!);
    }

    /// <inheritdoc />
    public override string ToString() {
        return Kind == StoreScopeKind.Keyed ? $"store '{Key}'" : Kind switch {
            StoreScopeKind.Only => "the only store",
            StoreScopeKind.Own => "the application's own store",
            _ => "no store"
        };
    }
}
