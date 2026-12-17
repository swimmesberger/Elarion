using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Jobs.JobsPackageDefaults")]

namespace Elarion.Jobs;

/// <summary>
/// The default registration of <c>Elarion.Jobs</c> (ADR-0152): the job store and its worker on the host's SQL session,
/// registered when the host names a SQL database (FR-046), with the options of <c>Elarion:Jobs</c>. A host without one
/// registers nothing, and a composed job then refuses the start, naming it (FR-047).
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class JobsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // A host that registered the store itself, with its own options, keeps them.
        if (elarion.Database is { IsSql: true }
            && elarion.Services.All(static descriptor => descriptor.ServiceType != typeof(IJobs)))
            elarion.Services.AddElarionJobs(elarion.Configuration);
    }
}
