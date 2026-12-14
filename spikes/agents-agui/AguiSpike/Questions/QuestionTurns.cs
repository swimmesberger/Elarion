using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AGUI.Abstractions;
using AGUI.Formatting;
using AguiSpike.AgUi;
using AguiSpike.FakeModel;
using Microsoft.Copilot;
using PermissionDecision = Microsoft.Copilot.Rpc.PermissionDecision;
using UIElicitationResponseAction = Microsoft.Copilot.Rpc.UIElicitationResponseAction;

namespace AguiSpike.Questions;

/// <summary>
/// Questions to the user as AG-UI <c>input_required</c> interrupts, driven by the agent runtime's own <c>ask_user</c>
/// tool: its question-and-choices form (the user-input handler) and its form variant (the elicitation handler). Elarion's
/// runtime wires neither handler, so this scenario opens its own runtime session beside it, and it writes AG-UI's SSE
/// with AGUI.Formatting alone: no IChatClient, no agent framework.
/// </summary>
public sealed class QuestionTurns(FakeModelHost fake, ILogger<QuestionTurns> logger) : IAsyncDisposable {
    private readonly ConcurrentDictionary<string, QuestionThread> _threads = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CopilotClient? _client;

    private sealed class QuestionThread {
        public required string Id { get; init; }

        public required bool Form { get; init; }

        public CopilotSession? Session { get; set; }

        public Channel<object> Events { get; } = Channel.CreateUnbounded<object>();

        public string? OpenMessage { get; set; }

        public string? PendingId { get; set; }

        public TaskCompletionSource<AGUIResume>? Pending { get; set; }
    }

    private sealed record Idle;

    private sealed record Asked(AGUIInterrupt Interrupt);

    public Task RunAsync(JsonElement body, Stream output, CancellationToken ct) {
        var input = body.Deserialize(AGUIJsonSerializerContext.Default.RunAgentInput)!;
        // The whole AG-UI wire, from the SDK: the events are ours, the framing is AGUI.Formatting's.
        return new SseEventStreamFormatter().WriteAsync(EventsAsync(input, ct), output, ct);
    }

    private async IAsyncEnumerable<BaseEvent> EventsAsync(RunAgentInput input, [EnumeratorCancellation] CancellationToken ct) {
        yield return new RunStartedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
        var form = input.ForwardedProperties is { ValueKind: JsonValueKind.Object } props &&
                   props.TryGetProperty("form", out var flag) && flag.ValueKind is JsonValueKind.True;
        var thread = _threads.GetOrAdd(input.ThreadId, id => new QuestionThread { Id = id, Form = form });

        if (input.Resume is { Count: > 0 } resume) {
            var entry = resume.FirstOrDefault(r => r.InterruptId == thread.PendingId);
            if (entry is null || thread.Pending is null) {
                yield return new RunErrorEvent { Code = "agui.resume_incomplete", Message = "The resume does not answer the open question." };
                yield break;
            }

            thread.PendingId = null;
            thread.Pending.TrySetResult(entry);
        }
        else {
            var text = input.Messages.OfType<AGUIUserMessage>().LastOrDefault()?.Content.Value as string ?? "";
            var session = thread.Session ??= await OpenAsync(thread, ct);
            await session.SendAsync(new MessageOptions { Prompt = text }, ct);
        }

        await foreach (var item in thread.Events.Reader.ReadAllAsync(ct)) {
            switch (item) {
                case BaseEvent e:
                    yield return e;
                    break;
                case Asked asked:
                    yield return new RunFinishedEvent {
                        ThreadId = input.ThreadId, RunId = input.RunId,
                        Outcome = new RunFinishedInterruptOutcome { Interrupts = [asked.Interrupt] }
                    };
                    yield break;
                case Idle:
                    yield return new RunFinishedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
                    yield break;
            }
        }
    }

    private async Task<CopilotSession> OpenAsync(QuestionThread thread, CancellationToken ct) {
        var client = await ClientAsync(ct);
        var options = new CreateSessionOptions { SessionId = "questions-" + thread.Id };
        options.Model = "endpoint/auto";
        options.GitHub = new SessionGitHubOptions { Capi = new CapiSessionOptions { Enabled = false } };
        options.Inference = new SessionInferenceOptions {
            DefaultProvider = "endpoint",
            Providers = [
                new NamedProviderConfig {
                    Name = "endpoint", Type = "anthropic", BaseUrl = fake.BaseUrl.ToString().TrimEnd('/'),
                    ApiKey = "test-key-0123456789"
                }
            ]
        };
        options.SystemMessage = new SystemMessageConfig { Mode = SystemMessageMode.Replace, Content = "Ask the user when unsure." };
        options.Tools = new SessionToolOptions { AvailableTools = ["builtin:ask_user"] };
        options.Skills = new SessionSkillOptions { Enabled = false };
        options.Permissions = new SessionPermissionOptions {
            OnRequest = static (_, _) => Task.FromResult(PermissionDecision.ApproveOnce())
        };
        options.Events = new SessionEventOptions { Streaming = true, OnEvent = evt => OnEvent(thread, evt) };
        options.Interaction = thread.Form
            ? new SessionInteractionOptions {
                AskUserVariant = AskUserVariant.Elicitation, OnElicitationRequest = context => ElicitAsync(thread, context)
            }
            : new SessionInteractionOptions { OnUserInputRequest = (request, _) => AskAsync(thread, request) };
        return await client.CreateSessionAsync(options, ct);
    }

    private void OnEvent(QuestionThread thread, SessionEvent evt) {
        var writer = thread.Events.Writer;
        switch (evt) {
            case AssistantMessageDeltaEvent { Data: { DeltaContent: { Length: > 0 } delta } data }:
                var id = data.MessageId ?? "m";
                if (thread.OpenMessage != id) {
                    CloseText(thread);
                    thread.OpenMessage = id;
                    writer.TryWrite(new TextMessageStartEvent { MessageId = id, Role = "assistant" });
                }

                writer.TryWrite(new TextMessageContentEvent { MessageId = id, Delta = delta });
                break;
            case ToolExecutionStartEvent { Data: { } start }:
                CloseText(thread);
                writer.TryWrite(new ToolCallStartEvent { ToolCallId = start.ToolCallId, ToolCallName = start.ToolName ?? "?" });
                writer.TryWrite(new ToolCallEndEvent { ToolCallId = start.ToolCallId });
                break;
            case SessionIdleEvent:
                CloseText(thread);
                writer.TryWrite(new Idle());
                break;
            case SessionErrorEvent { Data: var error }:
                logger.LogWarning("Question session error: {Error}", error?.Message);
                break;
        }
    }

    private static void CloseText(QuestionThread thread) {
        if (thread.OpenMessage is { } open) {
            thread.OpenMessage = null;
            thread.Events.Writer.TryWrite(new TextMessageEndEvent { MessageId = open });
        }
    }

    // ask_user's question-and-choices form: choices become an enum, free text a plain string.
    private async Task<UserInputResponse> AskAsync(QuestionThread thread, UserInputRequest request) {
        var answer = new JsonObject { ["type"] = "string" };
        if (request.Choices is { Count: > 0 } choices && request.AllowFreeform is not true)
            answer["enum"] = new JsonArray([.. choices.Select(static c => (JsonNode)c)]);
        else if (request.Choices is { Count: > 0 } suggested)
            answer["examples"] = new JsonArray([.. suggested.Select(static c => (JsonNode)c)]);
        var schema = new JsonObject {
            ["type"] = "object", ["properties"] = new JsonObject { ["answer"] = answer }, ["required"] = new JsonArray("answer")
        };
        var resume = await Park(thread, request.RequestId ?? Guid.CreateVersion7().ToString("N"), request.Question, schema);
        var text = resume.Payload is { ValueKind: JsonValueKind.Object } payload && payload.TryGetProperty("answer", out var a)
            ? a.GetString() ?? ""
            : "";
        return new UserInputResponse {
            Answer = resume.Status == "resolved" ? text : "",
            WasFreeform = request.Choices is not { Count: > 0 } || !request.Choices.Contains(text)
        };
    }

    // ask_user's form variant: the runtime hands over a JSON Schema form, which is AG-UI's responseSchema as it is.
    private async Task<ElicitationResult> ElicitAsync(QuestionThread thread, ElicitationContext context) {
        logger.LogInformation("Elicitation requested: mode {Mode}, source {Source}", context.Mode, context.ElicitationSource);
        try {
            return await ElicitCoreAsync(thread, context);
        }
        catch (Exception ex) {
            logger.LogError(ex, "Elicitation handler failed");
            throw;
        }
    }

    private async Task<ElicitationResult> ElicitCoreAsync(QuestionThread thread, ElicitationContext context) {
        var schema = JsonNode.Parse(JsonSerializer.Serialize(context.RequestedSchema, QuestionJson.Default.ElicitationSchema))!.AsObject();
        var resume = await Park(thread, context.RequestId ?? Guid.CreateVersion7().ToString("N"), context.Message, schema);
        if (resume.Status != "resolved" || resume.Payload is not { ValueKind: JsonValueKind.Object } payload)
            return new ElicitationResult { Action = UIElicitationResponseAction.Cancel };
        var content = new Dictionary<string, object>();
        foreach (var property in payload.EnumerateObject())
            content[property.Name] = property.Value.Clone();
        return new ElicitationResult { Action = UIElicitationResponseAction.Accept, Content = content };
    }

    private Task<AGUIResume> Park(QuestionThread thread, string id, string? message, JsonObject schema) {
        var pending = new TaskCompletionSource<AGUIResume>(TaskCreationOptions.RunContinuationsAsynchronously);
        thread.Pending = pending;
        thread.PendingId = id;
        CloseText(thread);
        thread.Events.Writer.TryWrite(new Asked(new AGUIInterrupt {
            Id = id, Reason = "input_required", Message = message, ResponseSchema = TurnBridge.Element(schema.ToJsonString())
        }));
        return pending.Task;
    }

    private async Task<CopilotClient> ClientAsync(CancellationToken ct) {
        await _gate.WaitAsync(ct);
        try {
            if (_client is not null)
                return _client;
            var root = Path.Combine(AppContext.BaseDirectory, "question-runtime");
            var home = Path.Combine(root, "home");
            Directory.CreateDirectory(Path.Combine(home, "tmp"));
            var environment = new Dictionary<string, string> {
                ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin", ["HOME"] = home,
                ["TMPDIR"] = Path.Combine(home, "tmp"), ["HTTPS_PROXY"] = "http://127.0.0.1:9",
                ["HTTP_PROXY"] = "http://127.0.0.1:9", ["NO_PROXY"] = "127.0.0.1,localhost"
            };
            var client = new CopilotClient(new CopilotClientOptions {
                Mode = CopilotClientMode.Empty,
                Runtime = RuntimeConnection.ForSpawnedStdio(Environment.GetEnvironmentVariable("COPILOT_CLI_PATH"), null,
                    environment, home, root, null),
                GitHub = new ClientGitHubOptions { UseLoggedInUser = false }
            });
            await client.StartAsync(ct);
            return _client = client;
        }
        finally {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync() {
        if (_client is not null)
            await _client.DisposeAsync();
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(ElicitationSchema))]
[System.Text.Json.Serialization.JsonSerializable(typeof(JsonElement))]
internal sealed partial class QuestionJson : System.Text.Json.Serialization.JsonSerializerContext;
