using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Hosting;
using Elarion.Authorization;
using Elarion.Hosting;
using Elarion.Idempotency;
using Elarion.Identity;
using Microsoft.Extensions.DependencyInjection;

// The composition entry's options live beside IHostApplicationBuilder, so they are in scope wherever the host composes.
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.Hosting;

/// <summary>The framework's own options of the composition entry (ADR-0152).</summary>
public static class ElarionBuilderExtensions {
    /// <summary>
    /// Names no database: the host runs without one, and the in-memory stand-ins of the framework's stores are
    /// registered, a unit of work that commits nothing and an idempotency store in process memory. Nothing registers
    /// them as a side effect; a host that names neither a database nor this does not start.
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <returns>The composition, for chaining.</returns>
    public static IElarionBuilder UseInMemory(this IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        elarion.UseDatabase(ElarionDatabase.InMemory);
        elarion.Services.AddElarionInMemoryStores();
        return elarion;
    }

    /// <summary>
    /// Says how long the start waits for the host's PostgreSQL database when it cannot be reached yet (ADR-0272), as after a
    /// reboot that brings the application up first: one minute unless this says otherwise. Then the start fails with the
    /// last reason. A database that answers and refuses, for example a wrong password, ends the start at once.
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="limit">
    /// The longest wait. <see cref="TimeSpan.Zero"/> does not ask at all, for a host that starts and serves without its
    /// database.
    /// </param>
    /// <returns>The composition, for chaining.</returns>
    public static IElarionBuilder WaitForDatabase(this IElarionBuilder elarion, TimeSpan limit) {
        ArgumentNullException.ThrowIfNull(elarion);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, TimeSpan.Zero);
        elarion.Options<DatabaseStartWaitOptions>().Limit = limit;
        return elarion;
    }

    /// <summary>
    /// Says who holds permissions (ADR-0141): every operation requires the permission named like it unless it declares
    /// otherwise, and <paramref name="configure"/> grants them, for example <c>grants =&gt; grants.GrantAll("admin")</c>.
    /// Without it the host grants nothing and warns at start.
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="configure">The grants.</param>
    /// <returns>The composition, for chaining.</returns>
    public static IElarionBuilder UseAuthorization(
        this IElarionBuilder elarion,
        Action<AuthorizationOptions> configure) {
        ArgumentNullException.ThrowIfNull(elarion);
        ArgumentNullException.ThrowIfNull(configure);
        elarion.Services.AddElarionAuthorization(configure);
        return elarion;
    }

    /// <summary>
    /// Says how the current user is read from the caller's claims, for example
    /// <c>user =&gt; user.UserIdClaimType = "sub"</c>.
    /// </summary>
    /// <param name="elarion">The composition.</param>
    /// <param name="configure">The claim types.</param>
    /// <returns>The composition, for chaining.</returns>
    public static IElarionBuilder UseCurrentUser(
        this IElarionBuilder elarion,
        Action<ClaimsCurrentUserOptions> configure) {
        ArgumentNullException.ThrowIfNull(elarion);
        ArgumentNullException.ThrowIfNull(configure);
        elarion.Services.AddElarionClaimsCurrentUser(configure);
        return elarion;
    }
}
