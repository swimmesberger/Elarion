using AwesomeAssertions;
using Elarion.Abstractions.Agents;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Agents;

/// <summary>
/// The agent session store of <c>Elarion.Agents.PostgreSql</c> on real PostgreSQL (ADR-0207): the store contract, its
/// tables from the package's migration stream, and a session's files going with it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlAgentSessionStoreTests(PostgreSqlAgentSessionStoreFixture fixture)
    : AgentSessionStoreContract, IClassFixture<PostgreSqlAgentSessionStoreFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override async ValueTask<IAgentSessionStore> CreateStoreAsync() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        return host.Services.GetRequiredService<IAgentSessionStore>();
    }

    [Fact]
    public async Task Deleting_a_session_deletes_its_files_rows() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        var store = host.Services.GetRequiredService<IAgentSessionStore>();
        var id = Guid.CreateVersion7().ToString("N");
        await store.CreateAsync(new AgentSession {
            Id = id, OwnerId = "ed", Agent = "assistant", CreatedAt = DateTimeOffset.UnixEpoch
        }, Ct);
        await store.WriteFileAsync(id, "session-state/events.jsonl", "{}\n", true, Ct);

        (await host.ScalarAsync<long>("SELECT count(*) FROM elarion_agent_session_files WHERE session_id = $1", id))
            .Should().Be(2, "the file and its directory");
        (await store.DeleteAsync(id, Ct)).Should().BeTrue();

        (await host.ScalarAsync<long>("SELECT count(*) FROM elarion_agent_session_files WHERE session_id = $1", id))
            .Should().Be(0);
    }

    [Fact]
    public async Task A_session_written_on_one_node_is_read_on_another() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var peer = fixture.CreatePeer(host);
        var id = Guid.CreateVersion7().ToString("N");
        await host.Services.GetRequiredService<IAgentSessionStore>().CreateAsync(new AgentSession {
            Id = id, OwnerId = "ed", TenantId = "t1", Agent = "assistant", CreatedAt = DateTimeOffset.UnixEpoch
        }, Ct);
        await host.Services.GetRequiredService<IAgentSessionStore>().WriteFileAsync(id, "a/b.txt", "hello", false, Ct);

        var other = peer.Services.GetRequiredService<IAgentSessionStore>();
        (await other.ListAsync("ed", "t1", Ct)).Select(static s => s.Id).Should().Contain(id);
        (await other.GetFileAsync(id, "a/b.txt", Ct))!.Content.Should().Be("hello");
    }

    [Fact]
    public async Task On_two_nodes_over_PostgreSQL_an_approval_is_answered_only_on_the_node_running_the_turn() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var peer = fixture.CreatePeer(host);
        var first = host.Services.GetRequiredService<IAgentSessionStore>();
        var second = peer.Services.GetRequiredService<IAgentSessionStore>();
        await using var a = AgentTestHost.Create(services: s => s.AddSingleton(first));
        await using var b = AgentTestHost.Create(services: s => s.AddSingleton(second));

        await AgentTwoNodeTests.AssertTurnStaysOnItsNodeAsync(a, b);
    }
}

public sealed class PostgreSqlAgentSessionStoreFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddElarionPostgreSqlAgentSessions();
    }
}
