using Elarion.Abstractions.Stores;

namespace Elarion.StoreLoop;

/// <summary>Which of the host's stores a scope is in, as a package that keeps rows in each of them asks it (ADR-0327).</summary>
internal static class StoreOfScope {
    /// <summary>
    /// The key of the store the scope of <paramref name="services"/> is in. <see langword="null"/> in the application's own store, in none,
    /// and on a host with one database: also where the application tells the scopes of its customers apart itself
    /// (<see cref="IScopeStore"/>), since the rows of all of them are in that database.
    /// </summary>
    public static string? KeyOf(IServiceProvider services) {
        return services.GetService(typeof(IStoreLoop)) is null ? null : StoreScope.In(services).Key;
    }
}
