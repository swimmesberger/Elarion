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
    // The operations of the module Jobs, as the module's generated registration registers them: only when the host
    // composes the module and has it switched on. Each records that it uses the job store, as a job does, so a host
    // without the store is refused before its provider is built, never at the first call.
    private static readonly Type[] Operations = [
        typeof(ListJobsHandler), typeof(GetJobHandler), typeof(RetryJobHandler), typeof(CancelJobHandler),
        typeof(RetryJobsHandler), typeof(CancelJobsHandler), typeof(ListQueuesHandler), typeof(PauseQueueHandler),
        typeof(ResumeQueueHandler), typeof(ListSchedulesHandler), typeof(PauseScheduleHandler),
        typeof(ResumeScheduleHandler), typeof(RunScheduleNowHandler), typeof(ListDeadMessagesHandler),
        typeof(GetDeadMessageHandler), typeof(RetryDeadMessageHandler), typeof(RemoveDeadMessageHandler),
        typeof(RetryDeadMessagesHandler)
    ];

    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // A host that registered the store itself, with its own options, keeps them.
        if (elarion.Database is { IsSql: true }
            && elarion.Services.All(static descriptor => descriptor.ServiceType != typeof(IJobs)))
            elarion.Services.AddElarionJobs(elarion.Configuration);

        AddModuleUses(elarion.Services);
    }

    private static void AddModuleUses(IServiceCollection services) {
        foreach (var operation in Operations)
            if (services.Any(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == operation))
                services.AddSingleton(new ElarionCapabilityUse {
                    Capability = ElarionCapability.Jobs, Module = "Jobs", Handler = operation.Name
                });
    }
}
