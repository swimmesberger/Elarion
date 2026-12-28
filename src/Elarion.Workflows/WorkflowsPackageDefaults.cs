using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Workflows;
using Elarion.Workflows.Operations;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Workflows.WorkflowsPackageDefaults")]

namespace Elarion.Workflows;

/// <summary>
/// The default registration of <c>Elarion.Workflows</c> (spec 0083, FR-002): the workflow store on the queues and the job
/// store, with its tables, registered when the host names a SQL database. A host without one registers nothing, and a
/// composed workflow then refuses the start, naming its class; so does the module Workflows (spec 0165), naming its two ways
/// out. A host without the package has no table of workflows.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class WorkflowsPackageDefaults : IElarionPackageDefaults {
    // The operations of the module Workflows, as its generated registration registers them: only when the host has the module
    // and has it switched on. Each records that it uses the store of the runs, as a workflow does, so a host without the store
    // is refused before its provider is built, never at the first call.
    private static readonly Type[] Operations = [
        typeof(ListWorkflowsHandler), typeof(ListRunsHandler), typeof(GetRunHandler), typeof(CancelRunHandler), typeof(CancelRunsHandler),
        typeof(RetryRunHandler), typeof(RetryRunsHandler), typeof(RetryRunFromHandler), typeof(AcceptRunChangeHandler),
        typeof(AcceptRunChangesHandler), typeof(SignalRunHandler)
    ];

    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Database is { IsSql: true }
            && elarion.Services.All(static descriptor => descriptor.ServiceType != typeof(IWorkflows)))
            elarion.Services.AddElarionWorkflows(elarion.Configuration);

        foreach (var operation in Operations)
            if (elarion.Services.Any(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == operation))
                elarion.Services.AddSingleton(new ElarionCapabilityUse {
                    Capability = ElarionCapability.Workflows, Module = "Workflows", Handler = operation.Name
                });
    }
}
