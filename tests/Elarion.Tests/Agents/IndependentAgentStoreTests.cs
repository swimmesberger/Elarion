using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Stores;
using Elarion.Agents;
using Elarion.Agents.Independent;
using Elarion.Agents.Independent.Operations;
using Elarion.AppPasswords;
using Elarion.Hosting;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Tenancy;
using Elarion.Abstractions.Results;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Agents;

/// <summary>Independent agents in a host with a store per tenant (spec 0167, FR-059 to FR-064; ADR-0329).</summary>
[Trait("Category", "Integration")]
public sealed class IndependentAgentStoreTests(PostgreSqlMigrationsFixture fixture) : IClassFixture<PostgreSqlMigrationsFixture> {
    private const string TenantClaim = "tenant_id";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(TenantHost Host, TenantHost Peer)> HostsAsync(string? resolved = null) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        var (host, peer) = (Node(), Node());
        await host.MigrateAsync(Ct);
        foreach (var tenant in new[] { "acme", "globex" }) await host.Stores.ProvisionAsync(tenant, cancellationToken: Ct);
        return (host, peer);

        TenantHost Node() => TenantHost.Create(services => {
            services.AddLogging();
            services.AddSeveralNodes();
            // As a host does that finds the store of a request by its host name.
            if (resolved is not null) services.AddSingleton<ITenantResolver>(new Resolved(resolved));
            services.AddElarionTenantStores(PostgreSqlTenantStores.On(catalog), static options => options.TenantClaim = TenantClaim);
            // The first registration counts.
            services.AddElarionAuthorization(static options =>
                options.GrantAll("admin").Grant("operator", TenancyPermissions.WholeApplication, IndependentAgentsModule.List));
            IndependentAgentFixture.AddApplication(services);
        });
    }

    private static async Task<T> InAsync<T>(TenantHost host, string? store, Func<IServiceProvider, ValueTask<T>> work, ClaimsPrincipal? user = null) {
        await using var scope = host.Enter(store);
        if (user is not null) {
            var context = new DispatchScopeContext();
            context.Set(user);
            scope.ServiceProvider.SeedScope(context);
        }

        return await work(scope.ServiceProvider);
    }

    private static ValueTask<Result<IndependentAgent>> PurposeAsync(IServiceProvider services, Guid agent, string instructions, long version = 0) {
        return services.GetRequiredService<IndependentAgents>().SetPurposeAsync(agent, version, new AgentPurpose { Instructions = instructions }, Ct);
    }

    private static async Task<Guid> AccountAsync(TenantHost host) {
        return await InAsync(host, null, async services => (await services.GetRequiredService<IServiceAccounts>().CreateAsync(
            new ServiceAccountDetails {
                Name = "Agent " + Guid.CreateVersion7().ToString("N"), AllowsAppPasswords = false,
                Permissions = [IndependentAgentFixture.ReadMail, IndependentAgentFixture.Write]
            }, Ct)).Value!.Id);
    }

    private static async Task TurnOnAsync(TenantHost host, string store, Guid agent, string instructions) {
        (await InAsync(host, store, services => PurposeAsync(services, agent, instructions))).IsSuccess.Should().BeTrue();
        (await InAsync(host, store, services => services.GetRequiredService<IndependentAgents>().TurnOnAsync(agent, Ct)))
            .IsSuccess.Should().BeTrue();
    }

    private static ValueTask<OccasionAnnouncement> AnnounceAsync(IServiceProvider services) {
        return services.GetRequiredService<IAgentOccasions>().AnnounceAsync(IndependentAgentFixture.MailArrived, "mail:1", "Mail 1 came.", Ct);
    }

    private static Task DrainAsync(TenantHost host, string store) {
        return host.Services.GetRequiredService<IQueueTestSupport>()
            .RunDueAsync(host.Services.GetRequiredService<IStoreLoop>().Store(store), 100, Ct);
    }

    private static async Task<long> TasksAsync(TenantHost host, string store) {
        return await InAsync(host, store, async services => await services.GetRequiredService<ISqlSession>()
            .QueryValueAsync<long>($"SELECT count(*) FROM elarion_agent_tasks WHERE state = 'completed'", Ct));
    }

    private static ClaimsPrincipal Person(string role, string? store = null) {
        var claims = new List<Claim> { new("sub", "u-1"), new(ClaimTypes.Role, role) };
        if (store is not null) claims.Add(new Claim(TenantClaim, store));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    [Theory]
    [InlineData(null)]
    // Whatever the application finds for a caller, here for the account: the store of a task is the one that has it.
    [InlineData("globex")]
    public async Task One_account_is_an_agent_of_each_store_that_has_a_purpose_for_it(string? resolved) {
        var (host, peer) = await HostsAsync(resolved);
        await using var _1 = host;
        await using var _2 = peer;
        var (both, one) = (await AccountAsync(host), await AccountAsync(host));
        await TurnOnAsync(host, "acme", both, "Answer for Acme.");
        await TurnOnAsync(host, "globex", both, "Answer for Globex.");
        await TurnOnAsync(host, "globex", one, "Also for Globex.");
        var runtime = host.Services.GetRequiredService<TaskRuntime>();
        List<string?> stores = [];
        runtime.Do = async (turn, ct) => {
            await TaskRuntime.CallAsync(turn, "drafts_create", """{"text":"Hello"}""", ct);
            return "Done.";
        };
        host.Services.GetRequiredService<InboxState>().Wrote = services => stores.Add(StoreScope.In(services).Key);

        var heard = await InAsync(host, "acme", AnnounceAsync);
        await DrainAsync(host, "globex");
        runtime.Turns.Should().BeEmpty("nothing happened in the other store");
        await DrainAsync(host, "acme");

        heard.Tasks.Should().ContainSingle().Which.ServiceAccountId.Should().Be(both);
        runtime.Turns.Should().ContainSingle().Which.SystemPrompt.Should().Contain("Answer for Acme.");
        stores.Should().Equal("acme");
        (await TasksAsync(host, "acme")).Should().Be(1);
        (await TasksAsync(host, "globex")).Should().Be(0);

        // Turned off in one store, it goes on in the other.
        await InAsync(host, "acme", services => services.GetRequiredService<IndependentAgents>().TurnOffAsync(both, Ct));
        (await InAsync(host, "acme", AnnounceAsync)).Tasks.Should().BeEmpty();
        (await InAsync(host, "globex", AnnounceAsync)).Tasks.Should().HaveCount(2);
    }

    [Fact]
    public async Task Only_who_works_for_the_whole_application_makes_an_account_an_agent_of_a_store() {
        var (host, peer) = await HostsAsync();
        await using var _1 = host;
        await using var _2 = peer;
        var account = await AccountAsync(host);
        var nobody = Guid.CreateVersion7();
        var ofStore = Person("admin", "acme");

        // Also with a role that would be enough outside the store, with no store in the sign-in, and with a wrong version.
        foreach (var (person, version) in new[] {
                     (ofStore, 0L), (ofStore, 3L), (Person("operator", "acme"), 0L), (Person("admin"), 0L)
                 }) {
            var refused = (await InAsync(host, "acme", services => PurposeAsync(services, account, "Mine.", version), person)).Error;
            refused.Should().NotBeNull();
            refused.Should().Be((await InAsync(host, "acme", services => PurposeAsync(services, nobody, "Mine.", version), person)).Error);
            refused!.Code.Should().Be(IndependentAgentErrorCodes.NotFound);
        }

        (await InAsync(host, "acme", services => services.GetRequiredService<IndependentAgents>().TurnOnAsync(account, Ct), ofStore))
            .Error!.Code.Should().Be(IndependentAgentErrorCodes.NotFound);

        (await InAsync(host, "acme", services => PurposeAsync(services, account, "Answer mails."), Person("operator"))).IsSuccess.Should().BeTrue();
        (await InAsync(host, "acme", services => PurposeAsync(services, account, "Answer mails soon.", 1), ofStore)).IsSuccess.Should().BeTrue();
        (await InAsync(host, "acme", services => services.GetRequiredService<IndependentAgents>().TurnOnAsync(account, Ct), ofStore))
            .Value!.ResponsibleUserId.Should().Be("u-1");
        (await InAsync(host, "globex", services => PurposeAsync(services, account, "Mine too.", 1), Person("admin", "globex")))
            .Error!.Code.Should().Be(IndependentAgentErrorCodes.NotFound);
    }

    [Fact]
    public async Task The_operations_show_the_people_of_a_store_only_its_agents_and_tasks() {
        var (host, peer) = await HostsAsync();
        await using var _1 = host;
        await using var _2 = peer;
        var (ofAcme, ofNobody) = (await AccountAsync(host), await AccountAsync(host));
        await TurnOnAsync(host, "acme", ofAcme, "Answer for Acme.");
        var task = (await InAsync(host, "acme", AnnounceAsync)).Tasks.Single().TaskId;

        ValueTask<Result<IndependentAgentList>> ListAsync(IServiceProvider services) => services
            .GetRequiredService<IOperation<ListIndependentAgents, Result<IndependentAgentList>>>().HandleAsync(new ListIndependentAgents(), Ct);
        async Task<Guid[]> SeenAsync(string store, ClaimsPrincipal person) => [
            .. (await InAsync(host, store, ListAsync, person)).Value.Agents.Select(static agent => agent.ServiceAccountId)
        ];

        (await SeenAsync("acme", Person("admin", "acme"))).Should().Equal(ofAcme);
        (await SeenAsync("globex", Person("admin", "globex"))).Should().BeEmpty("the accounts are those of all stores");
        (await SeenAsync("globex", Person("operator"))).Should().BeEquivalentTo([ofAcme, ofNobody]);

        async Task<string?> TaskAsync(string store) => (await InAsync(host, store, services => services
            .GetRequiredService<IOperation<GetAgentTask, Result<AgentTaskView>>>().HandleAsync(new GetAgentTask { Id = task }, Ct),
            Person("admin", store))).Error?.Code;
        (await TaskAsync("acme")).Should().BeNull();
        (await TaskAsync("globex")).Should().Be(IndependentAgentErrorCodes.TaskNotFound);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task In_no_store_and_in_the_applications_own_every_call_fails(bool own) {
        var (host, peer) = await HostsAsync();
        await using var _1 = host;
        await using var _2 = peer;
        var agent = await AccountAsync(host);
        await TurnOnAsync(host, "acme", agent, "Answer mails.");

        async Task<string?> CodeAsync<T>(Func<IndependentAgents, ValueTask<Result<T>>> call) {
            return (await InAsync(host, null, async services => {
                using var entered = own ? services.GetRequiredService<ITenantContext>().OwnStore() : null;
                return await call(services.GetRequiredService<IndependentAgents>());
            })).Error?.Code;
        }

        async Task<string?> ReadAsync<TQuery, TAnswer>(TQuery query, TAnswer? _) {
            return (await InAsync(host, null, async services => {
                using var entered = own ? services.GetRequiredService<ITenantContext>().OwnStore() : null;
                return await services.GetRequiredService<IHandler<TQuery, Result<TAnswer>>>().HandleAsync(query, Ct);
            })).Error?.Code;
        }

        string?[] codes = [
            await CodeAsync(agents => agents.SetPurposeAsync(agent, 0, new AgentPurpose { Instructions = "Mine." }, Ct)),
            await CodeAsync(agents => agents.TurnOnAsync(agent, Ct)), await CodeAsync(agents => agents.TurnOffAsync(agent, Ct)),
            await CodeAsync(agents => agents.RunNowAsync(agent, Ct)), await CodeAsync(agents => agents.RepeatTaskAsync(agent, Ct)),
            await ReadAsync(new ListIndependentAgents(), default(IndependentAgentList)),
            await ReadAsync(new ListAgentOccasions(), default(AgentOccasionList)), await ReadAsync(new ListAgentTasks(), default(AgentTaskPage)),
            await ReadAsync(new GetAgentTask { Id = agent }, default(AgentTaskView)),
            await CodeAsync<Unit>(async agents => await agents.CancelTaskAsync(agent, Ct) is { IsSuccess: false } failed ? failed.Error! : Unit.Value)
        ];
        codes.Should().HaveCount(10).And.AllBe(IndependentAgentErrorCodes.StoreRequired);

        Func<IServiceProvider, Task>[] without = [
            async services => await AnnounceAsync(services),
            async services => await services.GetRequiredService<IndependentAgents>().FindAsync(agent, Ct)
        ];
        foreach (var call in without)
            await FluentActions.Awaiting(() => InAsync(host, null, async services => {
                using var entered = own ? services.GetRequiredService<ITenantContext>().OwnStore() : null;
                await call(services);
                return true;
            })).Should().ThrowAsync<InvalidOperationException>().WithMessage("*in one of the host's stores*");
    }

    [Fact]
    public async Task Two_nodes_run_the_task_of_each_store_once_and_one_finds_what_the_other_left() {
        var (host, peer) = await HostsAsync();
        await using var _1 = host;
        await using var _2 = peer;
        var agent = await AccountAsync(host);
        foreach (var store in new[] { "acme", "globex" }) {
            await TurnOnAsync(host, store, agent, "Answer mails.");
            await InAsync(host, store, AnnounceAsync);
        }

        await Task.WhenAll(DrainAsync(host, "acme"), DrainAsync(peer, "acme"), DrainAsync(host, "globex"), DrainAsync(peer, "globex"));
        (await TasksAsync(host, "acme") + await TasksAsync(host, "globex")).Should().Be(2);
        (host.Services.GetRequiredService<TaskRuntime>().Turns.Count + peer.Services.GetRequiredService<TaskRuntime>().Turns.Count).Should().Be(2);

        // The message of an open task is gone: the upkeep of whichever node looks finds it, in the store that has it.
        await InAsync(host, "globex", AnnounceAsync);
        await InAsync(host, "globex", async services => await services.GetRequiredService<ISqlSession>().ExecuteAsync(
            $"DELETE FROM elarion_queue_messages", Ct) + await services.GetRequiredService<ISqlSession>().ExecuteAsync(
            $"UPDATE elarion_agent_tasks SET given_at = given_at - interval '2 hours' WHERE state = 'waiting'", Ct));
        await peer.Services.GetRequiredService<AgentTaskUpkeep>().RunAsync(Ct);
        await DrainAsync(peer, "globex");

        (await TasksAsync(host, "globex")).Should().Be(2);
        (await TasksAsync(host, "acme")).Should().Be(1);
    }

    private sealed class Resolved(string store) : ITenantResolver {
        public string? Resolve() => store;
    }
}
