using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AGUI.Abstractions;
using Elarion.Abstractions;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Results;

namespace Elarion.Agents.Operations;

/// <summary>
/// The Agents module (ADR-0207): the signed-in user's agent sessions as operations. A host that references
/// <c>Elarion.Agents</c> composes it. Its operations are on the operation wire and over connections, never on MCP or
/// offered to an agent; the agent run is <see cref="RunAgent"/>, an AG-UI stream the host maps over SSE (ADR-0211).
/// </summary>
[AppModule("Agents")]
public static partial class AgentsModule {
    /// <summary>The transports of the module's operations: not MCP, and never an agent's own tool.</summary>
    internal const OperationTransports Transports = OperationTransports.Rpc | OperationTransports.Connection;
}

/// <summary>A session as its owner sees it.</summary>
public sealed record AgentSessionView {
    /// <summary>The session's id.</summary>
    public required string Id { get; init; }

    /// <summary>The agent's name.</summary>
    public required string Agent { get; init; }

    /// <summary>The title, or <see langword="null"/>.</summary>
    public string? Title { get; init; }

    /// <summary>When the session was opened.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// How much the agent may do in the session (ADR-0212): the mode its owner chose, at most <see cref="MaxAccessMode"/>.
    /// </summary>
    public required AgentAccessMode AccessMode { get; init; }

    /// <summary>The most the owner may choose: the most the session's agent allows.</summary>
    public required AgentAccessMode MaxAccessMode { get; init; }

    internal static AgentSessionView From(AgentSession session, AgentSessions sessions) {
        return new AgentSessionView {
            Id = session.Id, Agent = session.Agent, Title = session.Title, CreatedAt = session.CreatedAt,
            AccessMode = sessions.EffectiveAccessMode(session), MaxAccessMode = sessions.MaxAccessMode(session.Agent)
        };
    }
}

/// <summary>Opens a session with an agent.</summary>
public sealed record CreateAgentSession : ICommand {
    /// <summary>The agent's name.</summary>
    [Required, StringLength(100)]
    public required string Agent { get; init; }

    /// <summary>A title, or <see langword="null"/>.</summary>
    [StringLength(200)]
    public string? Title { get; init; }
}

/// <summary>Opens a session with an agent, owned by the signed-in user.</summary>
[Operation("agents.sessions.create", Transports = AgentsModule.Transports)]
[RequireAuthenticated]
[Description("Opens a session with an agent.")]
public sealed class CreateAgentSessionHandler(AgentSessions sessions)
    : IHandler<CreateAgentSession, Result<AgentSessionView>> {
    /// <inheritdoc />
    public async ValueTask<Result<AgentSessionView>> HandleAsync(CreateAgentSession command, CancellationToken ct) {
        var created = await sessions.CreateAsync(command.Agent, command.Title, ct);
        return created.IsSuccess ? AgentSessionView.From(created.Value!, sessions) : created.Error;
    }
}

/// <summary>Lists the signed-in user's sessions.</summary>
public sealed record ListAgentSessions : IQuery;

/// <summary>The signed-in user's sessions, newest first, and the agents they may open one with.</summary>
public sealed record AgentSessionList {
    /// <summary>The sessions.</summary>
    public required IReadOnlyList<AgentSessionView> Sessions { get; init; }

    /// <summary>The names of the agents the application defines.</summary>
    public required IReadOnlyList<string> Agents { get; init; }
}

/// <summary>Lists the signed-in user's sessions in the current tenant.</summary>
[Operation("agents.sessions.list", Transports = AgentsModule.Transports)]
[RequireAuthenticated]
public sealed class ListAgentSessionsHandler(AgentSessions sessions) : IHandler<ListAgentSessions, Result<AgentSessionList>> {
    /// <inheritdoc />
    public async ValueTask<Result<AgentSessionList>> HandleAsync(ListAgentSessions query, CancellationToken ct) {
        var listed = await sessions.ListAsync(ct);
        if (!listed.IsSuccess)
            return listed.Error;
        return new AgentSessionList {
            Sessions = listed.Value!.Select(session => AgentSessionView.From(session, sessions)).ToArray(),
            Agents = sessions.Agents.Select(static agent => agent.Name).Order(StringComparer.Ordinal).ToArray()
        };
    }
}

/// <summary>Deletes one of the signed-in user's sessions.</summary>
public sealed record DeleteAgentSession : ICommand {
    /// <summary>The session's id.</summary>
    [Required, StringLength(64)]
    public required string SessionId { get; init; }
}

/// <summary>Deletes one of the signed-in user's sessions and everything kept for it.</summary>
[Operation("agents.sessions.delete", Transports = AgentsModule.Transports)]
[RequireAuthenticated]
public sealed class DeleteAgentSessionHandler(AgentSessions sessions) : IHandler<DeleteAgentSession, Result<Unit>> {
    /// <inheritdoc />
    public ValueTask<Result<Unit>> HandleAsync(DeleteAgentSession command, CancellationToken ct) {
        return sessions.DeleteAsync(command.SessionId, ct);
    }
}

/// <summary>Sets how much the agent may do in one of the signed-in user's sessions.</summary>
public sealed record SetAgentSessionAccessMode : ICommand {
    /// <summary>The session's id.</summary>
    [Required, StringLength(64)]
    public required string SessionId { get; init; }

    /// <summary>The mode, at most the session's <see cref="AgentSessionView.MaxAccessMode"/>.</summary>
    public required AgentAccessMode AccessMode { get; init; }
}

/// <summary>
/// Sets a session's access mode (ADR-0212): read-only lets the agent call only queries, read/write commands too, each
/// still after the user's approval. The owner chooses, up to the most the agent allows; the next tool call goes by it.
/// </summary>
[Operation("agents.sessions.setAccessMode", Transports = AgentsModule.Transports)]
[RequireAuthenticated]
[Description("Sets how much the agent may do in a session: read-only or read/write.")]
public sealed class SetAgentSessionAccessModeHandler(AgentSessions sessions)
    : IHandler<SetAgentSessionAccessMode, Result<AgentSessionView>> {
    /// <inheritdoc />
    public async ValueTask<Result<AgentSessionView>> HandleAsync(SetAgentSessionAccessMode command, CancellationToken ct) {
        var set = await sessions.SetAccessModeAsync(command.SessionId, command.AccessMode, ct);
        return set.IsSuccess ? AgentSessionView.From(set.Value!, sessions) : set.Error;
    }
}

/// <summary>Reads one of the signed-in user's sessions, for a client that reloads its thread.</summary>
public sealed record GetAgentSession : IQuery {
    /// <summary>The session's id.</summary>
    [Required, StringLength(64)]
    public required string SessionId { get; init; }
}

/// <summary>
/// A session's thread as a reloading client needs it (ADR-0211): the transcript as AG-UI messages, and the interrupts
/// its turn waits on, which the client's next run must resume.
/// </summary>
public sealed record AgentSessionThreadView {
    /// <summary>The session.</summary>
    public required AgentSessionView Session { get; init; }

    /// <summary>The transcript: AG-UI messages, in AG-UI's JSON, oldest first.</summary>
    public required IReadOnlyList<JsonElement> Messages { get; init; }

    /// <summary>The open interrupts, in AG-UI's JSON, as the last run's <c>RUN_FINISHED</c> carried them.</summary>
    public required IReadOnlyList<JsonElement> Interrupts { get; init; }
}

/// <summary>Reads one of the signed-in user's sessions: its transcript and its open interrupts.</summary>
[Operation("agents.sessions.get", Transports = AgentsModule.Transports)]
[RequireAuthenticated]
public sealed class GetAgentSessionHandler(AgentSessions sessions) : IHandler<GetAgentSession, Result<AgentSessionThreadView>> {
    /// <inheritdoc />
    public async ValueTask<Result<AgentSessionThreadView>> HandleAsync(GetAgentSession query, CancellationToken ct) {
        var read = await sessions.ReadAsync(query.SessionId, ct);
        if (!read.IsSuccess)
            return read.Error;
        var thread = read.Value!;
        return new AgentSessionThreadView {
            Session = AgentSessionView.From(thread.Session, sessions), Messages = thread.Messages, Interrupts = thread.Interrupts
        };
    }
}

/// <summary>Lists the models of the model endpoint.</summary>
public sealed record ListAgentModels : IQuery;

/// <summary>A model and its limits.</summary>
public sealed record AgentModelView {
    /// <summary>The model's name at the endpoint.</summary>
    public required string Name { get; init; }

    /// <summary>A name to show, or <see langword="null"/>.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Input tokens the model takes, when known.</summary>
    public int? ContextTokens { get; init; }

    /// <summary>Output tokens the model may answer with, when known.</summary>
    public int? MaxOutputTokens { get; init; }
}

/// <summary>The models of the model endpoint.</summary>
public sealed record AgentModelList {
    /// <summary>The models.</summary>
    public required IReadOnlyList<AgentModelView> Models { get; init; }

    /// <summary>The model an agent uses when it names none.</summary>
    public required string DefaultModel { get; init; }
}

/// <summary>Lists the models of the model endpoint, read at run time, with the configured limits.</summary>
[Operation("agents.models.list", Transports = AgentsModule.Transports)]
[RequireAuthenticated]
public sealed class ListAgentModelsHandler(AgentModelCatalog models, AgentsOptions options)
    : IHandler<ListAgentModels, Result<AgentModelList>> {
    /// <inheritdoc />
    public async ValueTask<Result<AgentModelList>> HandleAsync(ListAgentModels query, CancellationToken ct) {
        var listed = await models.ListAsync(ct);
        return new AgentModelList {
            DefaultModel = options.DefaultModel,
            Models = listed.Select(static model => new AgentModelView {
                Name = model.Name, DisplayName = model.DisplayName, ContextTokens = model.Limits?.ContextTokens,
                MaxOutputTokens = model.Limits?.MaxOutputTokens
            }).ToArray()
        };
    }
}

/// <summary>An AG-UI run of one of the signed-in user's sessions: the body the client posts, AG-UI's <c>RunAgentInput</c>.</summary>
public sealed record AgentRunRequest : ICommand {
    /// <summary>The run's input, in AG-UI's JSON; its <c>threadId</c> is the session's id.</summary>
    public required JsonElement Input { get; init; }
}

/// <summary>
/// The agent run (ADR-0211): a stream handler, mapped by the host over SSE with
/// <c>ElarionHttpResults.ToStreamResult&lt;AgentRunRequest, JsonElement&gt;(request, SseKeepAlive.Comment)</c>. Each item
/// is one AG-UI event in AG-UI's own JSON, whatever naming policy the application gives its JSON.
/// </summary>
/// <remarks>
/// A body that is not a <c>RunAgentInput</c>, and a thread that is not the caller's session, are refused before the
/// stream starts; protocol misuse after that ends the run with <c>RUN_ERROR</c> and an <c>agui.*</c> code. A consumer that
/// leaves before the run ends cancels the turn; a run that ended on interrupts leaves it parked for the resume. It is a
/// stream operation (ADR-0245): a caller reaches it through the host's mapping, it opens an application call for the
/// caller it admitted, and an agent's tool call inside the run still checks the turn's user.
/// </remarks>
[Operation]
[RequireAuthenticated]
public sealed class RunAgent(AgentSessions sessions) : IStreamHandler<AgentRunRequest, JsonElement> {
    /// <inheritdoc />
    public async ValueTask<Result<IAsyncEnumerable<JsonElement>>> HandleAsync(AgentRunRequest request, CancellationToken ct) {
        RunAgentInput? input;
        try {
            input = request.Input.ValueKind is JsonValueKind.Object
                ? request.Input.Deserialize(AGUIJsonSerializerContext.Default.RunAgentInput)
                : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) {
            return AppError.Validation($"The body is not an AG-UI RunAgentInput: {ex.Message}", AgentRunErrors.InvalidInput);
        }

        if (input is null || input.ThreadId.Length == 0)
            return AppError.Validation("The body is not an AG-UI RunAgentInput with a threadId.", AgentRunErrors.InvalidInput);

        var run = await sessions.RunAsync(input, ct);
        return run.IsSuccess
            ? Result<IAsyncEnumerable<JsonElement>>.Success(Serialize(run.Value!))
            : run.Error;
    }

    private static async IAsyncEnumerable<JsonElement> Serialize(IAsyncEnumerable<BaseEvent> events,
        [EnumeratorCancellation] CancellationToken ct = default) {
        await foreach (var e in events.WithCancellation(ct).ConfigureAwait(false))
            yield return AgentRunEvents.ToJson(e);
    }
}
