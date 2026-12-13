using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Previews;
using Elarion.Abstractions.Results;
using Elarion.Agents;
using Elarion.Auditing;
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

public sealed record ArchiveNote(int Id) : ICommand;

public sealed record PurgeNotes : ICommand;

/// <summary>What the Notes handlers saw: every call with its user, idempotency key and audit record.</summary>
public sealed class NotesState {
    private int _lastId;

    public ConcurrentQueue<Note> Notes { get; } = new();

    public int NextId() => Interlocked.Increment(ref _lastId);

    public ConcurrentQueue<(string Operation, string User, string? IdempotencyKey, AuditRecord? Audit)> Calls { get; } = new();

    public ConcurrentQueue<ImportNotes> Imports { get; } = new();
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

internal sealed class ArchiveNoteHandler : IHandler<ArchiveNote, Result<Unit>> {
    public ValueTask<Result<Unit>> HandleAsync(ArchiveNote command, CancellationToken ct) {
        return ValueTask.FromResult<Result<Unit>>(AppError.DecisionRequired("notes.archive_shared",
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
/// <c>wait</c> waits until the turn is aborted, <c>throw</c> fails. The turn ends with the last tool's answer.
/// </summary>
public sealed class ScriptedRuntime : IAgentRuntime {
    public ConcurrentQueue<AgentTurn> Turns { get; } = new();

    public ConcurrentQueue<string> Forgotten { get; } = new();

    public async Task RunTurnAsync(AgentTurn turn, CancellationToken ct) {
        Turns.Enqueue(turn);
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
                var replies = await Task.WhenAll(calls.Select((call, index) => {
                    var callParts = call.Split(' ', 2);
                    var callArguments = JsonDocument.Parse(callParts.Length > 1 ? callParts[1] : "{}").RootElement;
                    return turn.CallToolAsync(callParts[0], callArguments, $"call-{step}{(char)('a' + index)}", ct);
                }));
                last = string.Join(" | ", replies.Select(static r => r.Text));
                continue;
            }

            var parts = line.Split(' ', 3);
            using var arguments = JsonDocument.Parse(parts.Length > 2 ? parts[2] : "{}");
            var reply = await turn.CallToolAsync(parts[1], arguments.RootElement, $"call-{step}", ct);
            last = reply.Text;
        }

        turn.Emit(new AgentTextDelta { MessageId = "m1", Text = last });
        turn.Emit(new AgentTurnEnded { MessageId = "m1", Text = last });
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
        var options = new AgentsOptions();
        options.ModelEndpoint.BaseUrl = endpoint ?? new Uri("http://127.0.0.1:9/");
        options.Models["auto"] = new AgentModelLimits { ContextTokens = 150_000, MaxOutputTokens = 4096 };
        var builder = new AgentsBuilder(options);
        builder.Agent("assistant", agent => agent.Instructions("Help with notes.").Module("Notes"));
        configure?.Invoke(builder);

        var notes = new HandlerClientMetadata { Module = "Notes" };
        var dispatcher = new HandlerDispatcher()
            .Map<ListNotes, NoteList>("notes.list", client: notes)
            .Map<CreateNote, Note>("notes.create", idempotent: true, client: notes)
            .Map<ImportNotes, ImportOutcome>("notes.import", client: notes)
            .Map<ArchiveNote, Unit>("notes.archive", client: notes, errors: [
                new ErrorContract {
                    Code = "notes.archive_shared", Kind = ErrorKind.DecisionRequired,
                    Decision = new DecisionContract { Options = ["keep", "archive"] }
                }
            ])
            .Map<PurgeNotes, Unit>("notes.purge", HandlerTransports.All & ~HandlerTransports.Agent, client: notes)
            .Freeze();

        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.ConfigureElarionJson(json => json.EnableReflectionFallback = true);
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
        collection.AddScoped<IHandler<CreateNote, Result<Note>>, CreateNoteHandler>();
        collection.AddScoped<IHandler<ImportNotes, Result<ImportOutcome>>, ImportNotesHandler>();
        collection.AddScoped<IHandler<ArchiveNote, Result<Unit>>, ArchiveNoteHandler>();
        collection.AddScoped<IHandler<PurgeNotes, Result<Unit>>, PurgeNotesHandler>();
        collection.AddElarionAgents(options, directory);
        return new AgentTestHost(collection.BuildServiceProvider(), directory, owned);
    }

    /// <summary>Opens a session with <paramref name="agent"/> as <paramref name="user"/>.</summary>
    public async Task<string> OpenAsync(ClaimsPrincipal user, string agent = "assistant") {
        await using var scope = As(user);
        var created = await scope.ServiceProvider.GetRequiredService<AgentSessions>()
            .CreateAsync(agent, null, TestContext.Current.CancellationToken);
        return created.Value!.Id;
    }

    /// <summary>Runs a turn to its end, calling <paramref name="onApproval"/> for each approval it asks for.</summary>
    public async Task<List<AgentTurnItem>> RunAsync(ClaimsPrincipal user, string sessionId, string message,
        Func<AgentApprovalRequested, Task>? onApproval = null) {
        await using var scope = As(user);
        var started = await scope.ServiceProvider.GetRequiredService<AgentSessions>()
            .RunTurnAsync(sessionId, message, TestContext.Current.CancellationToken);
        if (!started.IsSuccess)
            throw new InvalidOperationException($"The turn did not start: {started.Error!.Code}");
        var items = new List<AgentTurnItem>();
        await foreach (var item in started.Value!) {
            items.Add(item);
            if (item is AgentApprovalRequested approval && onApproval is not null)
                await onApproval(approval);
        }

        return items;
    }

    /// <summary>Answers an approval as <paramref name="user"/>.</summary>
    public async Task AnswerAsync(ClaimsPrincipal user, string sessionId, string toolCallId, bool approve,
        string? reason = null) {
        await using var scope = As(user);
        var answered = await scope.ServiceProvider.GetRequiredService<AgentSessions>()
            .AnswerApprovalAsync(sessionId, toolCallId, approve, reason, TestContext.Current.CancellationToken);
        if (!answered.IsSuccess)
            throw new InvalidOperationException($"The approval was not answered: {answered.Error!.Code}");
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
