using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.Pipeline;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static Elarion.Tests.Pipeline.ConcurrencyFailureClassifierTests;

namespace Elarion.Tests.Messaging;

/// <summary>
/// A command whose transaction the database aborted runs again (spec 0020, ADR-0147); the integration event its failed
/// run wrote to the outbox rolled back with the transaction, so the event is published once, for the run that
/// committed — with an EF Core context enlisted in the session and without EF Core.
/// </summary>
[Trait("Category", "Integration")]
public sealed class OutboxRepeatedRunTests(PostgreSqlOutboxStoreFixture fixture)
    : IClassFixture<PostgreSqlOutboxStoreFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task AnAbortedRun_WritesNoOutboxMessage_SoTheEventIsPublishedOnce(StoreHost kind) {
        await using var host = await fixture.CreateHostAsync(kind, services => {
            services.ConfigureElarionJson(options => options.EnableReflectionFallback = true);
            services.AddSingleton(new EventSubscriptionDescriptor {
                ConsumerId = "Tests.RepeatedRunConsumer",
                EventType = typeof(RepeatedRunEvent),
                Plane = EventPlane.Integration,
                ServiceType = typeof(OutboxRepeatedRunTests),
                InvokeAsync = static (_, _, _, _) => ValueTask.CompletedTask
            });
        });
        var tag = Guid.NewGuid().ToString("N");
        await using var scope = host.CreateScope();
        var handler = new PublishingHandler(scope, tag);
        var pipeline = new TransactionDecorator<Command, Result<string>>(
            handler, scope.UnitOfWork, [], [], options: new TransactionOptions { RetryDelay = TimeSpan.Zero });

        var result = await pipeline.HandleAsync(new Command(), Ct);

        result.IsSuccess.Should().BeTrue();
        handler.Runs.Should().Be(2);
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1);
        (await host.ScalarAsync<long>(
                "SELECT count(*) FROM elarion_outbox_messages WHERE payload LIKE '%' || $1 || '%'", tag))
            .Should().Be(1);
    }

    private sealed record Command : ICommand;

    // Writes a business row and publishes an event in each run; the database aborts the first run after both.
    private sealed class PublishingHandler(StoreScope scope, string tag) : IHandler<Command, Result<string>> {
        public int Runs { get; private set; }

        public async ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
            Runs++;
            await scope.WriteBusinessRowAsync(tag, ct);
            await scope.Get<IIntegrationEventBus>().PublishAsync(new RepeatedRunEvent(tag), ct);
            if (Runs == 1) throw Postgres(PostgresErrorCodes.SerializationFailure);

            return Result<string>.Success("done");
        }
    }
}

public sealed record RepeatedRunEvent(string Tag) : IIntegrationEvent;
