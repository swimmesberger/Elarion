using Elarion.Abstractions.MultiTenancy;
using Elarion.Jobs;
using Elarion.Queues;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// Runs due jobs on the test through the code of the test support, on a host that also has a worker the test did not start.
/// </summary>
internal static class JobDrain {
    /// <summary>Runs the due jobs of the store <paramref name="scopes"/> reach.</summary>
    public static Task<IReadOnlyList<JobAttemptReport>> RunAsync(IServiceProvider services, IServiceScopeFactory? scopes = null,
        int maxRuns = 100) {
        return new JobTestSupport(new WithoutWorker(services)).RunDueAsync(
            scopes ?? services.GetRequiredService<IServiceScopeFactory>(), maxRuns, TestContext.Current.CancellationToken);
    }

    /// <summary>Starts the due schedules of the store <paramref name="scopes"/> reach.</summary>
    public static Task<IReadOnlyList<Guid>> StartSchedulesAsync(IServiceProvider services, IServiceScopeFactory? scopes = null) {
        return new JobTestSupport(new WithoutWorker(services)).StartDueSchedulesAsync(
            scopes ?? services.GetRequiredService<IServiceScopeFactory>(), TestContext.Current.CancellationToken);
    }

    /// <summary>Runs the due messages of every kind.</summary>
    public static IQueueTestSupport MessagesOf(IServiceProvider services) {
        return new WithoutWorker(services).GetRequiredService<IQueueTestSupport>();
    }

    // The host's services as a host without a worker has them.
    private sealed class WithoutWorker(IServiceProvider services) : IServiceProvider {
        public object? GetService(Type serviceType) {
            if (serviceType == typeof(QueueWorker)) return null;
            if (serviceType == typeof(IOptions<QueuesOptions>)) return Options.Create(new QueuesOptions { RunWorker = false });
            if (serviceType == typeof(IQueueTestSupport)) return new QueueTestSupport(this, services.GetRequiredService<QueueCatalog>());

            return services.GetService(serviceType);
        }
    }
}
