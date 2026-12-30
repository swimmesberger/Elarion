using Elarion.Abstractions;
using Elarion.Abstractions.Stores;

namespace Elarion.StoreDoors;

/// <summary>
/// Which store the operations of a battery work in, compiled into each package that has such operations (ADR-0327). On one database there is
/// nothing to ask.
/// </summary>
internal static class StoreDoor {
    /// <summary>
    /// The refusal of a call that is in none of the host's stores: whoever signed in without one must not see what is the whole
    /// application's. <see langword="null"/> for a call that is in one, or in the application's own.
    /// </summary>
    /// <param name="services">The services of the call's scope.</param>
    /// <param name="what">What the operations are about, such as <c>jobs</c>.</param>
    /// <param name="code">The module's code, such as <c>jobs.store_required</c>.</param>
    public static AppError? Refuse(IServiceProvider services, string what, string code) {
        return StoreScope.In(services).Kind == StoreScopeKind.None
            ? AppError.Forbidden($"This application keeps the {what} of each of its stores apart, and the call is in none of them.", code)
            : null;
    }

    /// <summary><see cref="Refuse"/>, also for a call in the application's own store, which has no tables of the battery.</summary>
    /// <inheritdoc cref="Refuse"/>
    public static AppError? RefuseOwnStoreToo(IServiceProvider services, string what, string code) {
        return Refuse(services, what, code)
               ?? (StoreScope.In(services).Kind == StoreScopeKind.Own
                   ? AppError.Forbidden($"The {what} are in the stores of this application, and its own has none. Name the store to look at.", code)
                   : null);
    }
}
