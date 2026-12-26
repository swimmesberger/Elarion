using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Workflows;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Workflows.WorkflowsPackageDefaults")]

namespace Elarion.Workflows;

/// <summary>
/// The default registration of <c>Elarion.Workflows</c> (spec 0083, FR-002): the workflow store on the queues and the job
/// store, with its tables, registered when the host names a SQL database. A host without one registers nothing, and a
/// composed workflow then refuses the start, naming its class. A host without the package has no table of workflows.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class WorkflowsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Database is { IsSql: true }
            && elarion.Services.All(static descriptor => descriptor.ServiceType != typeof(IWorkflows)))
            elarion.Services.AddElarionWorkflows(elarion.Configuration);
    }
}
