using Elarion.Jobs;
using Elarion.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Elarion.Tests.DurableObjects;

// The test objects of spec 0074 (Counter, Pairing, Drawing) live in Elarion.Tests.Fixtures, which the generators build as
// an application's module: their interfaces, handles and descriptors are the generated ones.

/// <summary>A scoped service, to tell the caller's scope from another.</summary>
public sealed class ScopeMarker {
    public Guid Id { get; } = Guid.NewGuid();
}

/// <summary>The test objects registered by their module's generated registration, on the job store's test host.</summary>
internal static class DurableObjectTestRegistration {
    /// <summary>
    /// The runtime, the module of the three test objects (their descriptors and the JSON metadata of their states, as the
    /// build writes them), the probe of the alarms and a scoped marker. <paramref name="drain"/> leaves out the host's own
    /// job worker, so the test support's drain runs the alarms with the test's clock.
    /// </summary>
    public static void Add(IServiceCollection services, bool drain = true) {
        services.AddElarionDurableObjects();
        if (drain) services.RemoveAll<JobWorker>();
        DurableObjectTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.TryAddSingleton<AlarmProbe>();
        services.TryAddScoped<ScopeMarker>();
        services.TryAddScoped<AfterCommitWork>();
        services.TryAddScoped<StoreScopeWriter>();
    }
}
