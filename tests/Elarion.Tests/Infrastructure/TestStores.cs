using Elarion.Abstractions.Stores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.Tests.Infrastructure;

/// <summary>
/// A host with several stores and no database: a scope says which one it is in, and starts in none. What a test of a battery's rules
/// needs of <c>Elarion.Tenancy</c>.
/// </summary>
internal static class TestStores {
    /// <summary>
    /// Adds the store of a scope and the loop across <paramref name="stores"/>. A scope that nobody put in a store is in the one
    /// <paramref name="resolve"/> finds, or in none.
    /// </summary>
    public static IServiceCollection AddTestStores(this IServiceCollection services, Func<IServiceProvider, StoreScope>? resolve = null,
        params string[] stores) {
        services.AddScoped(sp => new TestScopeStore(() => resolve?.Invoke(sp) ?? StoreScope.None));
        services.Replace(ServiceDescriptor.Scoped<IScopeStore>(static sp => sp.GetRequiredService<TestScopeStore>()));
        services.Replace(ServiceDescriptor.Singleton<IStoreLoop>(sp => new Loop(sp, stores)));
        return services;
    }

    /// <summary>Puts the scope of <paramref name="services"/> in <paramref name="store"/>.</summary>
    public static void EnterStore(this IServiceProvider services, StoreScope store) {
        services.GetRequiredService<TestScopeStore>().Current = store;
    }

    private sealed class Loop(IServiceProvider root, string[] stores) : IStoreLoop {
        public IServiceScopeFactory OwnStore => new Scopes(root, StoreScope.Own);

        public IServiceScopeFactory Store(string key) => new Scopes(root, StoreScope.Of(key));

        public async Task<IReadOnlyList<StoreRunResult>> ForEachStoreAsync(Func<IServiceScopeFactory, CancellationToken, Task> work,
            CancellationToken cancellationToken = default) {
            var results = new List<StoreRunResult>();
            foreach (var store in stores)
                try {
                    await work(Store(store), cancellationToken);
                    results.Add(new StoreRunResult { Store = store });
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
                    results.Add(new StoreRunResult { Store = store, Error = ex });
                }

            return results;
        }
    }

    private sealed class Scopes(IServiceProvider root, StoreScope store) : IServiceScopeFactory {
        public IServiceScope CreateScope() {
            var scope = root.CreateAsyncScope();
            scope.ServiceProvider.EnterStore(store);
            return scope;
        }
    }
}

/// <summary>The store a scope of <see cref="TestStores"/> is in.</summary>
internal sealed class TestScopeStore(Func<StoreScope> resolve) : IScopeStore {
    private StoreScope? _entered;

    public StoreScope Current {
        get => _entered ?? resolve();
        set => _entered = value;
    }
}
