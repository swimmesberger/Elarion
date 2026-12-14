using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AGUI.Abstractions;
using AGUI.Client;
using AwesomeAssertions;
using Elarion.Abstractions.Dispatch;
using Elarion.Agents;
using Elarion.Agents.Operations;
using Elarion.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Agents;

/// <summary>
/// The run endpoint over HTTP (ADR-0211), mapped as an application maps it, driven by the protocol's official .NET
/// client (<c>AGUI.Client</c>) and by raw requests: a text turn, an approval approved and declined, a decision and a
/// question, the refusals before the stream, and the comment keep-alive.
/// </summary>
public sealed class AgentRunInteropTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Web : IAsyncDisposable {
        private readonly WebApplication _app;
        private readonly string _directory;

        private Web(WebApplication app, string directory) {
            _app = app;
            _directory = directory;
            Url = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        }

        public Uri Url { get; }

        public IServiceProvider Services => _app.Services;

        public NotesState Notes => Services.GetRequiredService<NotesState>();

        public FakeTimeProvider Time => (FakeTimeProvider)Services.GetRequiredService<TimeProvider>();

        public static async Task<Web> StartAsync() {
            var directory = Path.Combine(Path.GetTempPath(), "elarion-agents-" + Guid.CreateVersion7().ToString("N"));
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Services.ConfigureElarionJson(json => json.EnableReflectionFallback = true);
            builder.Services.AddElarionHttpJson();
            AgentTestHost.Register(builder.Services, directory);
            var app = builder.Build();
            // Stands in for the host's authentication: the test names the signed-in user in a header.
            app.Use((context, next) => {
                if (context.Request.Headers["x-test-user"].ToString() is { Length: > 0 } user)
                    context.User = AgentTestHost.User(user, "editor");
                return next(context);
            });
            app.MapPost("/agents/run", static (JsonElement input) =>
                ElarionHttpResults.ToStreamResult<AgentRunRequest, JsonElement>(new AgentRunRequest { Input = input },
                    SseKeepAlive.Comment));
            await app.StartAsync(Ct);
            return new Web(app, directory);
        }

        public async Task<string> OpenAsync(ClaimsPrincipal user) {
            var context = new DispatchScopeContext();
            context.Set(user);
            await using var scope = Services.CreateDispatchScope(context);
            return (await scope.ServiceProvider.GetRequiredService<AgentSessions>().CreateAsync("assistant", null, Ct)).Value!.Id;
        }

        public HttpClient Client(string user) {
            var client = new HttpClient { BaseAddress = Url };
            client.DefaultRequestHeaders.Add("x-test-user", user);
            return client;
        }

        public async ValueTask DisposeAsync() {
            await _app.DisposeAsync();
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, true);
        }
    }

    private static AGUIChatClient ChatClient(HttpClient http, Web web) {
        return new AGUIChatClient(new AGUIChatClientOptions(http, new Uri(web.Url, "/agents/run").ToString()));
    }

    // One turn with the official client: send, answer what the run ends with, until it ends with nothing open.
    private static async Task<ChatResponse> ConverseAsync(AGUIChatClient client, string session, string message,
        Func<AIContent, AIContent> answer) {
        var options = new ChatOptions { ConversationId = session };
        List<ChatMessage> history = [new(ChatRole.User, message)];
        var response = await client.GetResponseAsync(history, options, Ct);
        for (var round = 0; round < 5; round++) {
            var open = response.Messages.SelectMany(static m => m.Contents)
                .Where(static c => c is ToolApprovalRequestContent or InterruptRequestContent).ToList();
            if (open.Count == 0)
                break;
            history.AddRange(response.Messages);
            history.Add(new ChatMessage(ChatRole.User, [.. open.Select(answer)]));
            response = await client.GetResponseAsync(history, options, Ct);
        }

        return response;
    }

    private static JsonElement Json(string json) {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task The_official_client_runs_a_text_turn() {
        await using var web = await Web.StartAsync();
        var session = await web.OpenAsync(AgentTestHost.User("ed", "editor"));
        using var http = web.Client("ed");

        var response = await ConverseAsync(ChatClient(http, web), session, "call notes_list {}",
            static _ => throw new InvalidOperationException("nothing to answer"));

        response.Text.Should().Contain("\"notes\"");
    }

    [Fact]
    public async Task The_official_client_approves_a_command() {
        await using var web = await Web.StartAsync();
        var session = await web.OpenAsync(AgentTestHost.User("ed", "editor"));
        using var http = web.Client("ed");

        var response = await ConverseAsync(ChatClient(http, web), session, """call notes_create {"title":"Groceries"}""",
            static content => ((ToolApprovalRequestContent)content).CreateResponse(true, null));

        web.Notes.Notes.Should().ContainSingle().Which.Author.Should().Be("ed");
        response.Text.Should().Contain("Groceries");
    }

    [Fact]
    public async Task The_official_client_declines_a_command() {
        await using var web = await Web.StartAsync();
        var session = await web.OpenAsync(AgentTestHost.User("ed", "editor"));
        using var http = web.Client("ed");

        var response = await ConverseAsync(ChatClient(http, web), session, """call notes_create {"title":"Groceries"}""",
            static content => ((ToolApprovalRequestContent)content).CreateResponse(false, "not now"));

        web.Notes.Notes.Should().BeEmpty();
        response.Text.Should().Contain("approval.declined");
    }

    [Fact]
    public async Task The_official_client_makes_a_decision() {
        await using var web = await Web.StartAsync();
        var session = await web.OpenAsync(AgentTestHost.User("ed", "editor"));
        using var http = web.Client("ed");
        var asked = new List<string>();

        var response = await ConverseAsync(ChatClient(http, web), session, """call notes_archive {"id":1}""", content => {
            if (content is ToolApprovalRequestContent approval)
                return approval.CreateResponse(true, null);
            var decision = (InterruptRequestContent)content;
            asked.Add(decision.Reason!);
            decision.ResponseSchema!.Value.GetProperty("properties").GetProperty("option").GetProperty("enum")
                .EnumerateArray().Select(static o => o.GetString()).Should().Equal("keep", "archive");
            return new InterruptResponseContent(decision.RequestId) { Payload = Json("""{"option":"keep"}""") };
        });

        asked.Should().Equal("elarion:decision");
        web.Notes.Archives.Last().Decisions!.Single().Option.Should().Be("keep");
        response.Text.Should().NotContain("error");
    }

    [Fact]
    public async Task The_official_client_answers_a_question() {
        await using var web = await Web.StartAsync();
        var session = await web.OpenAsync(AgentTestHost.User("ed", "editor"));
        using var http = web.Client("ed");

        var response = await ConverseAsync(ChatClient(http, web), session, "ask Which color?", static content => {
            var question = (InterruptRequestContent)content;
            question.Reason.Should().Be("input_required");
            question.Message.Should().Be("Which color?");
            return new InterruptResponseContent(question.RequestId) { Payload = Json("""{"answer":"red"}""") };
        });

        response.Text.Should().Be("answer: red");
    }

    [Fact]
    public async Task Another_users_thread_and_a_body_that_is_not_a_run_are_refused_before_the_stream() {
        await using var web = await Web.StartAsync();
        var session = await web.OpenAsync(AgentTestHost.User("ed", "editor"));
        using var rita = web.Client("rita");
        var body = JsonSerializer.Serialize(AgentTestHost.Input(session, "call notes_list {}"),
            AGUIJsonSerializerContext.Default.RunAgentInput);

        using var foreign = await rita.PostAsync("/agents/run", new StringContent(body, Encoding.UTF8, "application/json"), Ct);
        using var garbage = await rita.PostAsync("/agents/run", new StringContent("[1,2]", Encoding.UTF8, "application/json"), Ct);

        foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        foreign.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        (await foreign.Content.ReadAsStringAsync(Ct)).Should().Contain(AgentSessions.SessionNotFound).And.NotContain("RUN_STARTED");
        garbage.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        web.Services.GetRequiredService<IAgentRuntime>().Should().BeOfType<ScriptedRuntime>().Which.Turns.Should().BeEmpty();
    }

    [Fact]
    public async Task The_stream_carries_only_data_frames_and_keeps_alive_with_a_comment() {
        await using var web = await Web.StartAsync();
        var session = await web.OpenAsync(AgentTestHost.User("ed", "editor"));
        using var http = web.Client("ed");
        var body = JsonSerializer.Serialize(AgentTestHost.Input(session, "wait"), AGUIJsonSerializerContext.Default.RunAgentInput);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/agents/run") {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        await using var stream = await response.Content.ReadAsStreamAsync(Ct);
        using var reader = new StreamReader(stream);

        (await reader.ReadLineAsync(Ct)).Should().StartWith("data: {\"type\":\"RUN_STARTED\"");
        (await reader.ReadLineAsync(Ct)).Should().BeEmpty();
        string? line = null;
        var reading = reader.ReadLineAsync(Ct).AsTask();
        for (var i = 0; i < 100 && !reading.IsCompleted; i++) {
            web.Time.Advance(TimeSpan.FromSeconds(15));
            await Task.WhenAny(reading, Task.Delay(50, Ct));
        }

        line = await reading.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        line.Should().Be(": keep-alive", "an AG-UI client parses every data frame, and skips a comment");
    }
}
