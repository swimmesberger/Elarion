using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
using Elarion.Jobs.Operations;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Jobs.JobsPackageDefaults")]

namespace Elarion.Jobs;

/// <summary>
/// The default registration of <c>Elarion.Jobs</c> (ADR-0152): the job store and its worker on the host's SQL session,
/// registered when the host names a SQL database (FR-046), with the options of <c>Elarion:Jobs</c>. A host without one
/// registers nothing, and a composed job then refuses the start, naming it (FR-047). So does the module Jobs (spec 0082)
/// when it is composed and switched on: its operations read and change the store, and the start check names the module
/// and its two ways out, a SQL database or the module switched off.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class JobsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Uses(ElarionCapability.Jobs) && elarion.Database is { IsSql: true })
            elarion.Services.AddElarionJobs();
    }
}
