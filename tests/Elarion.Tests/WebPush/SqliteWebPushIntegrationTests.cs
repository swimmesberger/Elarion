using AwesomeAssertions;
using Elarion.Tests.Infrastructure;
using Elarion.WebPush;
using Elarion.WebPush.Sql;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.WebPush;

/// <summary>
/// The Web Push stores on SQLite, in an EF Core host and an EF-free host (ADR-0145): their tables come from the stores'
/// migration stream. SQLite runs in process, so these tests always run.
/// </summary>
public sealed class SqliteWebPushFixture : SqliteStoreFixture, IWebPushStoreFixture {
    /// <inheritdoc />
    public async Task<WebPushNode> NodeAsync(StoreHost kind, Action<IServiceCollection> configure) {
        var peer = CreatePeer(await GetHostAsync(kind), configure);
        return new WebPushNode(StoreHostView.Of(peer), peer);
    }

    /// <summary>The database file of the shared host of <paramref name="kind"/>.</summary>
    public async Task<string> ConnectionStringAsync(StoreHost kind) {
        return (await GetHostAsync(kind)).ConnectionString;
    }

    protected override void AddStore(IServiceCollection services) {
        services.AddElarionSqlWebPush(options => options.Subject = "mailto:ops@example.com");
    }
}

public sealed class SqliteWebPushIntegrationTests(SqliteWebPushFixture fixture)
    : WebPushStoreTestBase(fixture), IClassFixture<SqliteWebPushFixture> {
    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task SubscriptionStore_Upsert_StoresTheIdAndTimestampsAsTheEfCoreMappingDid(StoreHost kind) {
        await using var node = await NodeAsync(kind);
        var user = NewId();
        using var subscriber = new TestPushSubscriber(NewEndpoint());
        var seen = new DateTimeOffset(2026, 9, 30, 19, 0, 0, TimeSpan.Zero);

        await using (var scope = node.CreateScope())
            await scope.Get<IPushSubscriptionStore>()
                .UpsertAsync(subscriber.ToSubscription(user) with { CreatedAt = seen, LastSeenAt = seen }, TestToken);

        // What the columns literally hold: the id as upper-case text and the timestamp as text, the forms EF Core's
        // SQLite provider wrote, so rows of a taken-over table and new rows look alike.
        await using var connection = new SqliteConnection(await fixture.ConnectionStringAsync(kind));
        await connection.OpenAsync(TestToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT typeof(id), id, typeof(last_seen_on_utc), last_seen_on_utc FROM elarion_push_subscriptions WHERE user_id = $user";
        command.Parameters.AddWithValue("$user", user);
        await using var reader = await command.ExecuteReaderAsync(TestToken);
        (await reader.ReadAsync(TestToken)).Should().BeTrue();
        reader.GetString(0).Should().Be("text");
        var id = reader.GetString(1);
        id.Should().Be(id.ToUpperInvariant());
        Guid.TryParse(id, out _).Should().BeTrue();
        reader.GetString(2).Should().Be("text");
        reader.GetString(3).Should().Be("2026-09-30 19:00:00+00:00");
    }
}
