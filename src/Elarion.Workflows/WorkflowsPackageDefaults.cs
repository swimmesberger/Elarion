using System.Reflection;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Workflows.WorkflowsPackageDefaults")]

namespace Elarion.Workflows;

/// <summary>
/// The default registration of <c>Elarion.Workflows</c> (spec 0083, FR-002): the workflow store on the queues and the job
/// store, with its tables, registered when a module has a workflow, a type injects one of the contracts, or the host names the
/// module <c>Workflows</c> (spec 0165), and the host names a SQL database. A host without one registers nothing, and the use
/// then refuses the start. A host that uses no workflows has no table of them.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class WorkflowsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Uses(ElarionCapability.Workflows) && elarion.Database is { IsSql: true })
            elarion.Services.AddElarionWorkflows();
    }
}
