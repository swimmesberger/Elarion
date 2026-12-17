using AwesomeAssertions;
using Elarion.Messaging.InMemory;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Messaging;

public sealed class EventDispatchInterceptorTests {
    [Fact]
    public void AddElarionInMemoryIntegrationEventBus_RegistersTheTransactionInterceptorScoped() {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddElarionInMemoryIntegrationEventBus();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var interceptors = scope.ServiceProvider.GetServices<IInterceptor>().ToList();

        // The transaction interceptor alone: a SaveChanges outside a transaction commits nothing an event waits for,
        // since an event published outside a transaction is delivered at once.
        interceptors.Should().ContainSingle(interceptor => interceptor is EventDispatchTransactionInterceptor)
            .And.ContainSingle(interceptor => interceptor.GetType().Assembly == typeof(EventDispatchScope).Assembly);
    }
}
