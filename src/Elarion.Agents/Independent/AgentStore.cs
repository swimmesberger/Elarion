using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Stores;
using Elarion.StoreDoors;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Agents.Independent;

/// <summary>
/// The rules of a host with several stores (ADR-0329): the agents are in them, and the application's own has none. On one database
/// there is nothing to ask.
/// </summary>
internal static class AgentStore {
    /// <summary>The refusal of a call that is in none of the host's stores or in the application's own (FR-062, FR-063).</summary>
    public static AppError? Refuse(IServiceProvider services) {
        return services.GetService<IStoreLoop>() is null
            ? null
            : StoreDoor.RefuseOwnStoreToo(services, "independent agents", IndependentAgentErrorCodes.StoreRequired);
    }

    /// <summary><see cref="Refuse"/> for a call that has no result to answer it with.</summary>
    /// <exception cref="InvalidOperationException">The scope is in no store, or in the application's own.</exception>
    public static void Require(IServiceProvider services) {
        if (Refuse(services) is not null)
            throw new InvalidOperationException(
                "An independent agent is in one of the host's stores, and this scope is in none of them, or in the application's own. Open the "
                + "scope in that store first (IStoreLoop.Store; with Elarion.Tenancy also ITenantContext.Scope or ITenantLoop).");
    }

    /// <summary>
    /// Whether the caller may make an account an agent of this store (FR-061): code of the application, for which nobody is signed in,
    /// and whoever works for the whole application. The accounts are those of all stores, so the people of one do not choose among them.
    /// </summary>
    public static bool MayGiveFirstPurpose(IServiceProvider services) {
        if (services.GetService<IStoreLoop>() is null) return true;

        return services.GetService<ICurrentUser>() is not { IsAuthenticated: true }
               || services.GetService<IScopeStore>()?.CallerWorksForAllStores == true;
    }
}
