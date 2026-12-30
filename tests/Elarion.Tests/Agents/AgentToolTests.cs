using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Caching;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.Agents;
using Elarion.JsonRpc.Mcp;
using Elarion.Tests.Caching;
using Elarion.Workflows.Operations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Agents;

/// <summary>Spec 0058, "Call the application's operations as the signed-in user": the catalogue and the invoker.</summary>
public sealed class AgentToolTests {
    private static readonly AgentDefinition Assistant = new() {
        Name = "assistant", Tools = new ToolSelection { Modules = ["Notes"] }
    };

    private static JsonElement Json(string json) {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task Selection_by_module_chooses_its_agent_operations_but_not_one_that_opts_out() {
        await using var host = AgentTestHost.Create();
        var tools = host.Services.GetRequiredService<AgentToolCatalog>().For(Assistant);

        tools.Select(static t => t.Name).Should().Equal("notes_archive", "notes_create", "notes_import", "notes_list");
        tools.Single(static t => t.Name == "notes_list").IsQuery.Should().BeTrue();
        tools.Single(static t => t.Name == "notes_import").IsPreviewable.Should().BeTrue();
        var decision = tools.Single(static t => t.Name == "notes_archive").Decisions.Should().ContainSingle().Subject;
        decision.Key.Should().Be("notes.archive_shared");
        decision.Value.Options.Should().Equal("keep", "archive");
        decision.Value.PerItem.Should().BeFalse();
        tools.Single(static t => t.Name == "notes_create").InputSchema.GetProperty("properties")
            .TryGetProperty("title", out _).Should().BeTrue();
    }

    // Spec 0058, FR-009: the model is not offered the member that answers a decision. An MCP client's caller may answer, so
    // the schema MCP builds from the same request keeps it.
    [Fact]
    public async Task An_agents_schema_leaves_out_the_users_decisions_and_an_mcp_tools_keeps_them() {
        await using var host = AgentTestHost.Create();
        var tools = host.Services.GetRequiredService<AgentToolCatalog>().For(Assistant);
        var json = host.Services.GetRequiredService<IElarionJsonSerialization>().Options;

        Members(tools.Single(static t => t.Name == "notes_archive").InputSchema).Should().Equal("id");
        Members(RpcMcpInputSchema.Build(json.GetTypeInfo(typeof(ArchiveNote)), [])).Should().Equal("id", "decisions");
        Members(tools.Single(static t => t.Name == "notes_import").InputSchema)
            .Should().Equal("count", "preview", "previewFingerprint");
    }

    // Over the JSON metadata the build writes for a module, as an application has it: no reflection.
    [Theory]
    [InlineData(false, "preview", "previewFingerprint")]
    [InlineData(true, "preview", "preview_fingerprint")]
    public void Generated_metadata_names_the_preview_members_as_the_applications_options_do(
        bool snakeCase, string preview, string fingerprint) {
        var services = new ServiceCollection();
        CacheTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        WorkflowsModuleElarionModuleServices.ConfigureDefaultServices(services);
        if (snakeCase)
            services.ConfigureElarionJson(static json => json.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);
        using var provider = services.BuildServiceProvider();
        var json = provider.GetRequiredService<IElarionJsonSerialization>();
        var notes = new OperationClientMetadata { Module = "Notes" };
        // One request with constructor parameters and one with init properties.
        var catalog = new AgentToolCatalog(new OperationDispatcher()
            .Map<RenamePreviewedCacheNote.Command, RenamePreviewedCacheNote.Outcome>("cacheNotes.renamePreviewed", client: notes)
            .Map<RetryRun, RepairedRun>("workflows.runs.retry", client: notes)
            .Freeze(), json);

        var tools = catalog.For(Assistant);

        tools.Should().HaveCount(2).And.OnlyContain(static t => t.IsPreviewable);
        tools.Select(static t => t.PreviewMembers).Should()
            .AllBeEquivalentTo(new AgentPreviewMembers(preview, fingerprint, fingerprint));
    }

    private static IEnumerable<string> Members(JsonElement schema) {
        return schema.GetProperty("properties").EnumerateObject().Select(static p => p.Name);
    }

    [Fact]
    public async Task An_agent_with_no_selection_gets_no_operation() {
        await using var host = AgentTestHost.Create();
        host.Services.GetRequiredService<AgentToolCatalog>().For(new AgentDefinition { Name = "empty" })
            .Should().BeEmpty();
    }

    [Fact]
    public async Task Selection_by_name_and_exclusion_choose_exactly_what_they_name() {
        await using var host = AgentTestHost.Create();
        var catalog = host.Services.GetRequiredService<AgentToolCatalog>();

        catalog.For(new AgentDefinition {
            Name = "named", Tools = new ToolSelection { Operations = ["notes.list", "notes.purge"] }
        }).Select(static t => t.Operation).Should().Equal("notes.list");
        catalog.For(new AgentDefinition {
            Name = "except", Tools = new ToolSelection { Modules = ["Notes"], Excluded = ["notes.create", "notes.import"] }
        }).Select(static t => t.Operation).Should().Equal("notes.archive", "notes.list");
    }

    [Fact]
    public async Task A_permitted_call_runs_as_the_user_and_answers_its_result() {
        await using var host = AgentTestHost.Create();
        var invoker = host.Services.GetRequiredService<AgentToolInvoker>();
        var tool = host.Services.GetRequiredService<AgentToolCatalog>().For(Assistant).Single(static t => t.Name == "notes_create");

        var reply = await invoker.InvokeAsync(tool, Json("""{"title":"Groceries"}"""), AgentTestHost.User("ed", "editor"),
            new AgentCall { SessionId = "s1", ToolCallId = "toolu_1", Agent = "assistant" }, TestContext.Current.CancellationToken);

        reply.Succeeded.Should().BeTrue();
        reply.Data!.Value.GetProperty("author").GetString().Should().Be("ed");
        host.Notes.Calls.Should().ContainSingle().Which.User.Should().Be("ed");
    }

    // Spec 0150, FR-032: an agent's turn is work of the host; the model builds on the answer and does not ask again.
    [Fact]
    public async Task A_call_needs_a_current_answer() {
        var asked = new AskedFreshness();
        await using var host = AgentTestHost.Create(services: services => services.AddSingleton<IDispatchScopeInitializer>(asked));
        var invoker = host.Services.GetRequiredService<AgentToolInvoker>();
        var tool = host.Services.GetRequiredService<AgentToolCatalog>().For(Assistant).Single(static t => t.Name == "notes_list");

        await invoker.InvokeAsync(tool, Json("{}"), AgentTestHost.User("ed", "editor"),
            new AgentCall { SessionId = "s1", ToolCallId = "toolu_1", Agent = "assistant" }, TestContext.Current.CancellationToken);

        asked.Last.Should().Be(CacheFreshness.Current);
    }

    private sealed class AskedFreshness : IDispatchScopeInitializer {
        public CacheFreshness? Last { get; private set; }

        public void Initialize(IServiceProvider callScope, DispatchScopeContext context) {
            Last = context.TryGet<CacheFreshness>(out var asked) ? asked : null;
        }
    }

    [Fact]
    public async Task A_forbidden_call_answers_an_error_member_and_writes_nothing() {
        await using var host = AgentTestHost.Create();
        var invoker = host.Services.GetRequiredService<AgentToolInvoker>();
        var tool = host.Services.GetRequiredService<AgentToolCatalog>().For(Assistant).Single(static t => t.Name == "notes_create");

        var reply = await invoker.InvokeAsync(tool, Json("""{"title":"Groceries"}"""), AgentTestHost.User("rita", "reader"),
            new AgentCall { SessionId = "s1", ToolCallId = "toolu_1", Agent = "assistant" }, TestContext.Current.CancellationToken);

        reply.Succeeded.Should().BeFalse();
        reply.ErrorCode.Should().Be("forbidden");
        using var text = JsonDocument.Parse(reply.Text);
        text.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("forbidden");
        host.Notes.Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_payload_answers_the_field_errors() {
        await using var host = AgentTestHost.Create();
        var invoker = host.Services.GetRequiredService<AgentToolInvoker>();
        var tool = host.Services.GetRequiredService<AgentToolCatalog>().For(Assistant).Single(static t => t.Name == "notes_create");

        var reply = await invoker.InvokeAsync(tool, Json("""{"title":"no"}"""), AgentTestHost.User("ed", "editor"),
            new AgentCall { SessionId = "s1", ToolCallId = "toolu_1", Agent = "assistant" }, TestContext.Current.CancellationToken);

        reply.Succeeded.Should().BeFalse();
        using var text = JsonDocument.Parse(reply.Text);
        text.RootElement.GetProperty("error").GetProperty("data").GetProperty("fieldErrors").GetProperty("title")[0]
            .GetString().Should().Contain("3 to 40");
    }

    [Fact]
    public async Task Each_call_runs_as_the_user_of_its_own_turn() {
        await using var host = AgentTestHost.Create();
        var invoker = host.Services.GetRequiredService<AgentToolInvoker>();
        var tool = host.Services.GetRequiredService<AgentToolCatalog>().For(Assistant).Single(static t => t.Name == "notes_list");
        var ct = TestContext.Current.CancellationToken;

        await Task.WhenAll(
            invoker.InvokeAsync(tool, Json("{}"), AgentTestHost.User("ed", "editor"),
                new AgentCall { SessionId = "s-ed", ToolCallId = "a", Agent = "assistant" }, ct),
            invoker.InvokeAsync(tool, Json("{}"), AgentTestHost.User("rita", "reader"),
                new AgentCall { SessionId = "s-rita", ToolCallId = "b", Agent = "assistant" }, ct));

        host.Notes.Calls.Select(static c => c.User).Should().BeEquivalentTo(["ed", "rita"]);
    }

    [Fact]
    public async Task The_calls_key_is_the_idempotency_key_and_the_session_and_call_are_on_the_audit_record() {
        await using var host = AgentTestHost.Create();
        var invoker = host.Services.GetRequiredService<AgentToolInvoker>();
        var tool = host.Services.GetRequiredService<AgentToolCatalog>().For(Assistant).Single(static t => t.Name == "notes_create");

        await invoker.InvokeAsync(tool, Json("""{"title":"Groceries"}"""), AgentTestHost.User("ed", "editor"),
            new AgentCall { SessionId = "s1", ToolCallId = "toolu_42", Agent = "assistant" }, TestContext.Current.CancellationToken);

        var call = host.Notes.Calls.Should().ContainSingle().Subject;
        var key = AgentCall.KeyFor("s1", "toolu_42");
        call.IdempotencyKey.Should().Be(key);
        call.Audit!.Details.Should().Contain(AgentToolInvoker.SessionIdDetail, "s1")
            .And.Contain(AgentToolInvoker.ToolCallKeyDetail, key);
    }

    [Fact]
    public void A_calls_key_is_bounded_whatever_the_ids_length_and_differs_between_sessions() {
        // An endpoint may pack state into the id: hundreds of characters of [A-Za-z0-9_-].
        var longId = "toolu_" + string.Concat(Enumerable.Repeat("Ab0_-", 200));

        AgentCall.KeyFor("s1", longId).Should().HaveLength(70).And.StartWith("agent-").And.MatchRegex("^agent-[0-9a-f]{64}$");
        AgentCall.KeyFor("s1", longId).Should().Be(AgentCall.KeyFor("s1", longId));
        AgentCall.KeyFor("s1", "toolu_001").Should().NotBe(AgentCall.KeyFor("s2", "toolu_001"));
        new AgentCall { SessionId = "s1", ToolCallId = longId, Agent = "a" }.ToolCallId.Should().Be(longId);
    }

    [Fact]
    public void An_audit_detail_the_handler_sets_wins_over_a_call_detail() {
        var scope = new Elarion.Auditing.AuditScope();
        scope.SetCallDetail("agent.session_id", "s1");
        scope.Begin("notes.create", "Notes", "ed", "note");
        scope.AddDetail("agent.session_id", "from-handler");
        scope.AddDetail("reason", "x");

        scope.BuildRecord(Elarion.Abstractions.Auditing.AuditOutcome.Succeeded, null).Details
            .Should().Contain("agent.session_id", "from-handler").And.Contain("reason", "x");
    }

    [Fact]
    public void Spec0077_FR007_AnAgentsSelectionThatNamesAModuleNotComposed_FailsTheStart() {
        var options = new AgentsOptions();
        options.ModelEndpoint.BaseUrl = new Uri("http://127.0.0.1:9/");
        new AgentsBuilder(options).Agent("helper", static agent => agent.Module("Note"));
        using var services = new ServiceCollection()
            .AddSingleton(options)
            .AddSingleton<IAgentRuntime>(new ScriptedRuntime())
            .AddSingleton<IRpcMcpMetadataSource>(new RpcMcpMetadataSource([
                new RpcMcpMethodMetadata {
                    MethodName = "notes.list", RequestType = typeof(ListNotes), Module = "Notes",
                    Transports = Elarion.Abstractions.OperationTransports.Agent
                }
            ]))
            .BuildServiceProvider();

        AgentsStartCheck.Check(services).Should()
            .StartWith("The tool selection of agent 'helper' names the module 'Note', which the application does not compose.");
    }
}
