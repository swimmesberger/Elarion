using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Tests.Infrastructure;
using Elarion.WebPush;
using Elarion.WebPush.Sql;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.WebPush;

/// <summary>
/// The Web Push stores on PostgreSQL, in an EF Core host and an EF-free host (ADR-0145): their tables come from the
/// stores' migration stream. Skips when Docker is unavailable.
/// </summary>
public sealed class PostgreSqlWebPushFixture : PostgreSqlStoreFixture, IWebPushStoreFixture {
    /// <inheritdoc />
    public async Task<WebPushNode> NodeAsync(StoreHost kind, Action<IServiceCollection> configure) {
        var peer = CreatePeer(await GetHostAsync(kind), configure);
        return new WebPushNode(StoreHostView.Of(peer), peer);
    }

    protected override void AddStore(IServiceCollection services) {
        services.AddElarionSqlWebPush(options => options.Subject = "mailto:ops@example.com");
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlWebPushIntegrationTests(PostgreSqlWebPushFixture fixture)
    : WebPushStoreTestBase(fixture), IClassFixture<PostgreSqlWebPushFixture> {
    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SubscriptionStore_SubscribeRacingAnUncommittedInsert_IsGuardedAgainstTheCommittedWinner(
        StoreHost kind) {
        await using var node = await NodeAsync(kind);
        var (alice, mallory) = (NewId(), NewId());
        var endpoint = NewEndpoint();
        using var victim = new TestPushSubscriber(endpoint);
        using var attacker = new TestPushSubscriber(endpoint);

        // Alice's insert holds the unique-index entry uncommitted, so Mallory's statement for the same endpoint waits on
        // it and then evaluates the guard against Alice's committed row: there is no window between a check and a
        // write for Mallory to slip through.
        await using var aliceScope = node.CreateScope();
        await using var transaction = await aliceScope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, TestToken);
        (await aliceScope.Get<IPushSubscriptionStore>().UpsertAsync(victim.ToSubscription(alice), TestToken))
            .Should().BeTrue();

        var malloryWrite = Task.Run(async () => {
            await using var scope = node.CreateScope();
            return await scope.Get<IPushSubscriptionStore>().UpsertAsync(attacker.ToSubscription(mallory), TestToken);
        }, TestToken);
        await transaction.CommitAsync(TestToken);

        (await malloryWrite).Should().BeFalse();
        await using var verify = node.CreateScope();
        var stored = (await verify.Get<IPushSubscriptionStore>().ListByUsersAsync([alice, mallory], TestToken)).Single();
        stored.UserId.Should().Be(alice);
        stored.Auth.Should().Be(victim.Auth);
    }
}
