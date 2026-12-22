using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using AGUI.Abstractions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Previews;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Agents;
using Elarion.Agents;
using Elarion.Auditing;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Agents;

// The application the agent tests run against: a Notes module wired by hand (the test project runs no generator), a
// scripted agent runtime, and the agents' services as a host composed by hand registers them.

public sealed record ListNotes : IQuery;

public sealed record Note(int Id, string Title, string Author);

public sealed record NoteList(IReadOnlyList<Note> Notes);

public sealed record CreateNote : ICommand {
    public required string Title { get; init; }
}

public sealed record ImportNotes(int Count, bool Preview = false, string? PreviewFingerprint = null) : IPreviewableRequest;

public sealed record ImportOutcome(int Count) : IPreviewOutcome<ImportOutcome> {
    public string? PreviewFingerprint { get; init; }

    public ImportOutcome WithPreviewFingerprint(string? fingerprint) => this with { PreviewFingerprint = fingerprint };
}

public sealed record ArchiveNote(int Id) : ICommand, IDecidingRequest {
    public IReadOnlyList<DecisionAnswer>? Decisions { get; init; }
}

public sealed record PurgeNotes : ICommand;

/// <summary>What the Notes handlers saw: every call with its user, idempotency key and audit record.</summary>
public sealed class NotesState {
    private int _lastId;

    public ConcurrentQueue<Note> Notes { get; } = new();

    public int NextId() => Interlocked.Increment(ref _lastId);

    public ConcurrentQueue<(string Operation, string User, string? IdempotencyKey, AuditRecord? Audit)> Calls { get; } = new();

    public ConcurrentQueue<ImportNotes> Imports { get; } = new();

    public ConcurrentQueue<ArchiveNote> Archives { get; } = new();
}

/// <summary>Captures the idempotency key a tool call seeds.</summary>
public sealed class CapturingKeySeed : IIdempotencyKeySeed {
    public string? Key { get; private set; }

    public void Seed(string? key) => Key = key;
}

internal sealed class ListNotesHandler(NotesState state, ICurrentUser user) : IHandler<ListNotes, Result<NoteList>> {
    public ValueTask<Result<NoteList>> HandleAsync(ListNotes query, CancellationToken ct) {
        if (!user.IsInRole("reader") && !user.IsInRole("editor"))
            return ValueTask.FromResult<Result<NoteList>>(AppError.Forbidden("Access denied.", "forbidden"));
        state.Calls.Enqueue(("notes.list", user.UserId, null, null));
        return ValueTask.FromResult<Result<NoteList>>(new NoteList(state.Notes.ToArray()));
    }
}

internal sealed class CreateNoteHandler(NotesState state, ICurrentUser user, CapturingKeySeed seed, AuditScope audit)
    : IHandler<CreateNote, Result<Note>> {
    public ValueTask<Result<Note>> HandleAsync(CreateNote command, CancellationToken ct) {
        if (!user.IsInRole("editor"))
            return ValueTask.FromResult<Result<Note>>(AppError.Forbidden("Access denied.", "forbidden"));
        if (command.Title.Length is < 3 or > 40)
            return ValueTask.FromResult<Result<Note>>(AppError.Validation("The note is not valid.",
                new Dictionary<string, string[]> { ["title"] = ["The title needs 3 to 40 characters."] }));

        audit.Begin("notes.create", "Notes", user.UserId, "note");
        var record = audit.BuildRecord(AuditOutcome.Succeeded, null);
        audit.End();
        var note = new Note(state.NextId(), command.Title, user.UserId);
        state.Notes.Enqueue(note);
        state.Calls.Enqueue(("notes.create", user.UserId, seed.Key, record));
        return ValueTask.FromResult<Result<Note>>(note);
    }
}

internal sealed class ImportNotesHandler(NotesState state) : IHandler<ImportNotes, Result<ImportOutcome>> {
    public const string Fingerprint = "fp-1";

    public ValueTask<Result<ImportOutcome>> HandleAsync(ImportNotes command, CancellationToken ct) {
        state.Imports.Enqueue(command);
        // Stands in for the preview decorator: a preview answers the outcome with its fingerprint, a commit must send it.
        if (command.Preview)
            return ValueTask.FromResult<Result<ImportOutcome>>(new ImportOutcome(command.Count) { PreviewFingerprint = Fingerprint });
        return ValueTask.FromResult<Result<ImportOutcome>>(command.PreviewFingerprint == Fingerprint
            ? new ImportOutcome(command.Count)
            : AppError.Conflict("The preview changed.", "preview.changed"));
    }
}

internal sealed class ArchiveNoteHandler(NotesState state) : IHandler<ArchiveNote, Result<Unit>> {
    public ValueTask<Result<Unit>> HandleAsync(ArchiveNote command, CancellationToken ct) {
        state.Archives.Enqueue(command);
        // Asks until the person decided, as a [RequiresDecision] handler does.
        return ValueTask.FromResult<Result<Unit>>(command.Decisions?.Any(static d => d.Code == "notes.archive_shared") is true
            ? Unit.Value
            : AppError.DecisionRequired("notes.archive_shared",
                "The note is shared; keep it for the others or archive it for everyone?"));
    }
}

internal sealed class PurgeNotesHandler : IHandler<PurgeNotes, Result<Unit>> {
    public ValueTask<Result<Unit>> HandleAsync(PurgeNotes command, CancellationToken ct) {
        return ValueTask.FromResult<Result<Unit>>(Unit.Value);
    }
}

/// <summary>
/// A scripted runtime: each line of the message is a step. <c>call &lt;tool&gt; &lt;json&gt;</c> calls a tool,
/// <c>both &lt;call&gt; &amp;&amp; &lt;call&gt;</c> calls two at once, <c>ask &lt;question&gt;</c> asks the user,
/// <c>mcp &lt;server&gt; &lt;tool&gt; [readonly]</c> calls a remote MCP tool (with its <c>readOnlyHint</c>),
/// <c>wait</c> waits until the turn is cancelled, <c>throw</c> fails. The turn ends with the last step's answer. Like
/// a real runtime, it announces a message's tool calls before they run.
/// </summary>
public sealed class ScriptedRuntime : IAgentRuntime {
    public ConcurrentQueue<AgentTurn> Turns { get; } = new();

    public ConcurrentQueue<string> Forgotten { get; } = new();

    public async Task RunTurnAsync(AgentTurn turn, CancellationToken ct) {
        Turns.Enqueue(turn);
        var messageId = $"m-{Turns.Count}";
        var last = "";
        var step = 0;
        foreach (var line in turn.Message.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
            step++;
            if (line == "wait") {
                await Task.Delay(Timeout.Infinite, ct);
                continue;
            }

            if (line == "throw")
                throw new InvalidOperationException("scripted failure");

            if (line.StartsWith("both ", StringComparison.Ordinal)) {
                // Two calls the model made in one message, open at once, as models do.
                var calls = line["both ".Length..].Split(" && ");
                turn.Emit(new AgentToolCallsRequested {
                    ToolCallIds = calls.Select((_, index) => $"call-{step}{(char)('a' + index)}").ToArray()
                });
                var replies = await Task.WhenAll(calls.Select((call, index) => {
                    var callParts = call.Split(' ', 2);
                    var callArguments = JsonDocument.Parse(callParts.Length > 1 ? callParts[1] : "{}").RootElement;
                    return turn.CallToolAsync(callParts[0], callArguments, $"call-{step}{(char)('a' + index)}", ct);
                }));
                last = string.Join(" | ", replies.Select(static r => r.Text));
                continue;
            }

            if (line.StartsWith("mcp ", StringComparison.Ordinal)) {
                // A remote tool, as the runtime asks for it: the host decides whether it runs, and the runtime runs it.
                var mcp = line.Split(' ');
                var id = $"call-{step}";
                turn.Emit(new AgentToolCallsRequested { ToolCallIds = [id] });
                using var none = JsonDocument.Parse("{}");
                turn.Emit(new AgentToolCallStarted { ToolCallId = id, Tool = $"{mcp[1]}-{mcp[2]}", Arguments = none.RootElement.Clone() });
                var approved = await turn.ApproveMcpCallAsync(mcp[1], mcp[2], none.RootElement, id,
                    mcp.Length > 3 && mcp[3] == "readonly" ? true : null, ct);
                last = approved.Outcome is AgentApprovalOutcome.Approved
                    ? $"ran {mcp[2]}"
                    : $"refused {mcp[2]}: {approved.Outcome}";
                turn.Emit(new AgentToolCallFinished {
                    ToolCallId = id, Succeeded = approved.Outcome is AgentApprovalOutcome.Approved, Content = last
                });
                continue;
            }

            if (line.StartsWith("ask ", StringComparison.Ordinal)) {
                using var schema = JsonDocument.Parse("""
                    {"type":"object","properties":{"answer":{"type":"string"}},"required":["answer"]}
                    """);
                var answer = await turn.AskAsync($"q-{step}", line["ask ".Length..], schema.RootElement, null, ct);
                last = answer is { Resolved: true, Payload: { } payload } ? "answer: " + payload.GetProperty("answer").GetString() : "no answer";
                continue;
            }

            var parts = line.Split(' ', 3);
            turn.Emit(new AgentToolCallsRequested { ToolCallIds = [$"call-{step}"] });
            using var arguments = JsonDocument.Parse(parts.Length > 2 ? parts[2] : "{}");
            var reply = await turn.CallToolAsync(parts[1], arguments.RootElement, $"call-{step}", ct);
            last = reply.Text;
        }

        turn.Emit(new AgentUsage { Model = "scripted", InputTokens = 10, OutputTokens = 5, CacheReadTokens = 2 });
        turn.Emit(new AgentTextDelta { MessageId = messageId, Text = last });
        turn.Emit(new AgentTurnEnded { MessageId = messageId, Text = last });
    }

    public ValueTask ForgetSessionAsync(string sessionId, CancellationToken ct) {
        Forgotten.Enqueue(sessionId);
        return ValueTask.CompletedTask;
    }
}

public sealed class AgentTestHost : IAsyncDisposable {
    private readonly ServiceProvider _services;

    private readonly bool _ownsDirectory;

    private AgentTestHost(ServiceProvider services, string directory, bool ownsDirectory) {
        _services = services;
        Directory = directory;
        _ownsDirectory = ownsDirectory;
    }

    public IServiceProvider Services => _services;

    public string Directory { get; }

    public NotesState Notes => _services.GetRequiredService<NotesState>();

    public ScriptedRuntime Runtime => (ScriptedRuntime)_services.GetRequiredService<IAgentRuntime>();

    public T Get<T>() where T : notnull => _services.GetRequiredService<T>();

    public FakeTimeProvider Time => (FakeTimeProvider)_services.GetRequiredService<TimeProvider>();

    public static ClaimsPrincipal User(string id, params string[] roles) {
        var claims = new List<Claim> { new("sub", id) };
        claims.AddRange(roles.Select(static role => new Claim(ClaimTypes.Role, role)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    /// <param name="configure">Configures the agents, after the default <c>assistant</c> agent.</param>
    /// <param name="runtime">The runtime; a <see cref="ScriptedRuntime"/> when neither it nor <paramref name="services"/>
    /// registers one.</param>
    /// <param name="services">Registers more services (an agent runtime) before the agents'.</param>
    /// <param name="directory">The session directory; a new one, deleted with the host, when omitted.</param>
    /// <param name="endpoint">The model endpoint; a refusing address when omitted.</param>
    public static AgentTestHost Create(Action<AgentsBuilder>? configure = null, IAgentRuntime? runtime = null,
        Action<IServiceCollection>? services = null, string? directory = null, Uri? endpoint = null) {
        var owned = directory is null;
        directory ??= Path.Combine(Path.GetTempPath(), "elarion-agents-" + Guid.CreateVersion7().ToString("N"));
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.ConfigureElarionJson(json => json.EnableReflectionFallback = true);
        Register(collection, directory, configure, runtime, services, endpoint);
        return new AgentTestHost(collection.BuildServiceProvider(), directory, owned);
    }

    /// <summary>Registers the Notes application, the runtime and the agents' services, as <see cref="Create"/> does.</summary>
    public static void Register(IServiceCollection collection, string directory, Action<AgentsBuilder>? configure = null,
        IAgentRuntime? runtime = null, Action<IServiceCollection>? services = null, Uri? endpoint = null) {
        var options = new AgentsOptions();
        options.ModelEndpoint.BaseUrl = endpoint ?? new Uri("http://127.0.0.1:9/");
        options.Models["auto"] = new AgentModelLimits { ContextTokens = 150_000, MaxOutputTokens = 4096 };
        var builder = new AgentsBuilder(options);
        builder.Agent("assistant", agent => agent.Instructions("Help with notes.").Module("Notes")
            .AccessMode(AgentAccessMode.ReadWrite, AgentAccessMode.ReadWrite));
        configure?.Invoke(builder);

        var notes = new OperationClientMetadata { Module = "Notes" };
        var dispatcher = new OperationDispatcher()
            .Map<ListNotes, NoteList>("notes.list", client: notes)
            .Map<CreateNote, Note>("notes.create", idempotent: true, client: notes)
            .Map<ImportNotes, ImportOutcome>("notes.import", client: notes)
            .Map<ArchiveNote, Unit>("notes.archive", client: notes, errors: [
                new ErrorContract {
                    Code = "notes.archive_shared", Kind = ErrorKind.DecisionRequired,
                    Decision = new DecisionContract { Options = ["keep", "archive"] }
                }
            ])
            .Map<PurgeNotes, Unit>("notes.purge", OperationTransports.All & ~OperationTransports.Agent, client: notes)
            .Freeze();

        collection.AddElarionClaimsCurrentUser();
        collection.AddElarionAuditing();
        collection.AddSingleton(dispatcher);
        collection.AddSingleton<NotesState>();
        collection.AddSingleton<TimeProvider>(new FakeTimeProvider(DateTimeOffset.Parse("2026-12-13T12:00:00Z")));
        services?.Invoke(collection);
        if (runtime is not null || collection.All(static d => d.ServiceType != typeof(IAgentRuntime)))
            collection.AddSingleton(runtime ?? new ScriptedRuntime());
        collection.AddScoped<CapturingKeySeed>();
        collection.AddScoped<IIdempotencyKeySeed>(static sp => sp.GetRequiredService<CapturingKeySeed>());
        collection.AddScoped<IHandler<ListNotes, Result<NoteList>>, ListNotesHandler>();
        collection.AddWayIn<ListNotes, Result<NoteList>>();
        collection.AddScoped<IHandler<CreateNote, Result<Note>>, CreateNoteHandler>();
        collection.AddWayIn<CreateNote, Result<Note>>();
        collection.AddScoped<IHandler<ImportNotes, Result<ImportOutcome>>, ImportNotesHandler>();
        collection.AddWayIn<ImportNotes, Result<ImportOutcome>>();
        collection.AddScoped<IHandler<ArchiveNote, Result<Unit>>, ArchiveNoteHandler>();
        collection.AddWayIn<ArchiveNote, Result<Unit>>();
        collection.AddScoped<IHandler<PurgeNotes, Result<Unit>>, PurgeNotesHandler>();
        collection.AddWayIn<PurgeNotes, Result<Unit>>();
        collection.AddElarionAgents(options, directory);
        collection.AddScoped<IStreamHandler<Elarion.Agents.Operations.AgentRunRequest, JsonElement>, Elarion.Agents.Operations.RunAgent>();
        collection.AddStreamWayIn<Elarion.Agents.Operations.AgentRunRequest, JsonElement>();
    }

    /// <summary>Opens a session with <paramref name="agent"/> as <paramref name="user"/>.</summary>
    public async Task<string> OpenAsync(ClaimsPrincipal user, string agent = "assistant") {
        await using var scope = As(user);
        var created = await scope.ServiceProvider.GetRequiredService<AgentSessions>()
            .CreateAsync(agent, null, TestContext.Current.CancellationToken);
        return created.Value!.Id;
    }

    /// <summary>The AG-UI input of a run that sends <paramref name="message"/>.</summary>
    public static RunAgentInput Input(string sessionId, string message) {
        return new RunAgentInput {
            ThreadId = sessionId, RunId = Guid.CreateVersion7().ToString("N"),
            Messages = [new AGUIUserMessage { Id = Guid.CreateVersion7().ToString("N"), Content = new AGUIContent(message) }]
        };
    }

    /// <summary>Runs <paramref name="input"/> as <paramref name="user"/> and reads every event of the run.</summary>
    public async Task<AgentRunResult> RunAsync(ClaimsPrincipal user, RunAgentInput input) {
        await using var scope = As(user);
        var started = await scope.ServiceProvider.GetRequiredService<AgentSessions>()
            .RunAsync(input, TestContext.Current.CancellationToken);
        if (!started.IsSuccess)
            throw new InvalidOperationException($"The run did not start: {started.Error!.Code}");
        var events = new List<BaseEvent>();
        await foreach (var e in started.Value!.WithCancellation(TestContext.Current.CancellationToken))
            events.Add(e);
        return new AgentRunResult(events);
    }

    /// <summary>Runs a message as <paramref name="user"/>: one run, which may end on interrupts.</summary>
    public Task<AgentRunResult> RunAsync(ClaimsPrincipal user, string sessionId, string message) {
        return RunAsync(user, Input(sessionId, message));
    }

    /// <summary>Resumes the thread's open interrupts as <paramref name="user"/>.</summary>
    public Task<AgentRunResult> ResumeAsync(ClaimsPrincipal user, string sessionId, params AGUIResume[] resume) {
        return RunAsync(user, new RunAgentInput {
            ThreadId = sessionId, RunId = Guid.CreateVersion7().ToString("N"), Resume = resume
        });
    }

    /// <summary>
    /// Runs a message, then resumes each run's interrupts with <paramref name="answer"/> until a run ends without any;
    /// returns every run.
    /// </summary>
    public async Task<List<AgentRunResult>> RunToEndAsync(ClaimsPrincipal user, string sessionId, string message,
        Func<AGUIInterrupt, AGUIResume> answer) {
        var runs = new List<AgentRunResult> { await RunAsync(user, sessionId, message) };
        while (runs[^1].Interrupts.Count > 0 && runs.Count < 10)
            runs.Add(await ResumeAsync(user, sessionId, runs[^1].Interrupts.Select(answer).ToArray()));
        return runs;
    }

    /// <summary>A resume entry that answers <paramref name="interrupt"/> with <paramref name="payload"/>.</summary>
    public static AGUIResume Answer(AGUIInterrupt interrupt, string payload) {
        using var document = JsonDocument.Parse(payload);
        return new AGUIResume { InterruptId = interrupt.Id, Status = ResumeStatus.Resolved, Payload = document.RootElement.Clone() };
    }

    /// <summary>A resume entry that approves (or declines) an approval.</summary>
    public static AGUIResume Approve(AGUIInterrupt interrupt, bool approved = true, string? reason = null) {
        var payload = new System.Text.Json.Nodes.JsonObject { ["approved"] = approved };
        if (reason is not null)
            payload["reason"] = reason;
        return Answer(interrupt, payload.ToJsonString());
    }

    /// <summary>A resume entry that cancels <paramref name="interrupt"/>.</summary>
    public static AGUIResume Cancel(AGUIInterrupt interrupt) {
        return new AGUIResume { InterruptId = interrupt.Id, Status = ResumeStatus.Cancelled };
    }

    /// <summary>A scope that runs as <paramref name="user"/>, as a transport's dispatch scope does.</summary>
    public AsyncServiceScope As(ClaimsPrincipal user) {
        var context = new DispatchScopeContext();
        context.Set(user);
        return _services.CreateDispatchScope(context);
    }

    public async ValueTask DisposeAsync() {
        await _services.DisposeAsync();
        if (_ownsDirectory && System.IO.Directory.Exists(Directory))
            System.IO.Directory.Delete(Directory, true);
    }
}

/// <summary>The events of one run, with what the tests read off them.</summary>
public sealed record AgentRunResult(List<BaseEvent> Events) {
    public RunFinishedEvent? Finished => Events.OfType<RunFinishedEvent>().SingleOrDefault();

    public RunErrorEvent? Error => Events.OfType<RunErrorEvent>().SingleOrDefault();

    public IList<AGUIInterrupt> Interrupts => (Finished?.Outcome as RunFinishedInterruptOutcome)?.Interrupts ?? [];

    public List<ToolCallResultEvent> Results => Events.OfType<ToolCallResultEvent>().ToList();

    public string Text => string.Concat(Events.OfType<TextMessageContentEvent>().Select(static e => e.Delta));

    public IEnumerable<string> Types => Events.Select(static e => e.Type);
}
