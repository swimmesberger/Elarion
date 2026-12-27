using Elarion.Jobs;
using Elarion.Queues;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>What a host starts to run jobs, for tests that build the services without a host: the worker and the schedules.</summary>
internal static class JobNode {
    public static async Task<QueueWorker> StartAsync(IServiceProvider services) {
        var worker = services.GetRequiredService<QueueWorker>();
        await services.GetRequiredService<JobUpkeep>().StartAsync(TestContext.Current.CancellationToken);
        await worker.StartAsync(TestContext.Current.CancellationToken);
        return worker;
    }

    public static async Task StopAsync(IServiceProvider services) {
        await services.GetRequiredService<JobUpkeep>().StopAsync(CancellationToken.None);
        await services.GetRequiredService<QueueWorker>().StopAsync(CancellationToken.None);
    }
}
