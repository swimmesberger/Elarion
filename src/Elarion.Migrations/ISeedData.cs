using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Migrations;

/// <summary>
/// Seed data: development and demo rows that make a fresh database pleasant to work with — sample customers, a few
/// orders — loaded by <c>db seed</c> (and <c>db reset --seed</c>) and by a test that asks for it, never by the
/// migration plan (ADR-0154). Data the application cannot run without is not seed data; it is
/// <see cref="IRequiredData"/>, a step of the plan.
/// </summary>
/// <remarks>
/// <para>
/// A seed runs through the application's own services: a fresh scope per seed, from which it resolves the SQL session,
/// an EF Core context or the handler sender, so that it writes rows the way the application does. It runs inside an
/// application call (<c>ApplicationCall</c>, spec 0086, FR-042): a handler it sends is not asked who may call, and one
/// that is no operation runs; a <c>[RequireResource]</c> handler is refused, as the scope has no user. Its writes commit as
/// those services commit them; nothing is recorded, and <c>db seed</c> runs every seed every time, so write it to be
/// run on a database that already holds its rows, or run it after <c>db reset</c>.
/// </para>
/// <para>
/// Implementations are stateless singletons, registered with
/// <see cref="MigrationServiceCollectionExtensions.AddSeedData{T}"/> or a
/// <c>[GenerateContractSetRegistration(typeof(ISeedData))]</c> method; seeds run in the order they were registered.
/// </para>
/// </remarks>
public interface ISeedData {
    /// <summary>A short description, printed by <c>db seed</c>.</summary>
    string Description { get; }

    /// <summary>Writes the rows.</summary>
    /// <param name="services">A fresh scope of the application's services, disposed after the seed.</param>
    /// <param name="cancellationToken">Cancels the seed.</param>
    Task SeedAsync(IServiceProvider services, CancellationToken cancellationToken);
}

/// <summary>Runs the registered <see cref="ISeedData"/> (ADR-0154).</summary>
public static class SeedDataServiceProviderExtensions {
    /// <summary>
    /// Runs every registered <see cref="ISeedData"/> in registration order, each in a fresh scope of
    /// <paramref name="services"/>, and returns them in the order they ran. A seed that throws stops the run; the
    /// seeds before it keep what they wrote.
    /// </summary>
    /// <param name="services">The application's root service provider.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    public static async Task<IReadOnlyList<ISeedData>> SeedAsync(this IServiceProvider services,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(services);
        var seeds = services.GetServices<ISeedData>().ToList();
        foreach (var seed in seeds) {
            await using var scope = services.CreateAsyncScope();
            // A seed runs as the code of its module (ADR-0172), so the SQL session takes on the module's database role
            // when the host enforces module boundaries.
            using var code = ModuleCode.EnterIfTracked(scope.ServiceProvider, seed.GetType());
            // A seed is the application's own code with no caller, so it runs as the application: a handler it sends
            // through the handler sender runs (spec 0086, FR-042).
            using var call = ApplicationCall.Begin();
            await seed.SeedAsync(scope.ServiceProvider, cancellationToken);
        }

        return seeds;
    }
}
