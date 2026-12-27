using Elarion.Abstractions.Jobs;
using Elarion.Jobs;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>DI registration for <see cref="IJobContext"/> and the <see cref="JobCatalog"/> (ADR-0221).</summary>
public static class JobContextServiceCollectionExtensions {
    /// <summary>
    /// Registers the scoped <see cref="IJobContext"/>, which answers "no job" until a worker runs a job in its scope, and
    /// the singleton <see cref="JobCatalog"/> of the registered <see cref="JobDescriptor"/>s. The generated
    /// <c>AddElarion</c> calls it, so every handler can inject <see cref="IJobContext"/> without the jobs package; once it
    /// is registered, the generated pipeline of a <c>[Job]</c> handler that runs in a transaction attaches the job's
    /// completion stage.
    /// </summary>
    public static IServiceCollection AddElarionJobContext(this IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);
        // A job is a message of a queue, whose run ends it.
        services.AddElarionMessageContext();
        services.TryAddScoped<JobRun>();
        services.TryAddScoped<IJobContext>(static sp => sp.GetRequiredService<JobRun>());
        // The jobs of the modules, and the jobs another package makes of its own declarations: the run of a workflow is a
        // job (spec 0083).
        services.TryAddSingleton(static sp => new JobCatalog(sp.GetServices<JobDescriptor>()
            .Concat(sp.GetServices<IJobDescriptorSource>().SelectMany(static source => source.Descriptors))));
        return services;
    }
}
