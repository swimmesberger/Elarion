using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Results;

namespace Elarion.Agents.Operations;

/// <summary>
/// The Agents module (ADR-0207): the signed-in user's agent sessions as operations. A host that references
/// <c>Elarion.Agents</c> composes it. Its operations are on the operation wire and over connections, never on MCP or
/// offered to an agent; the streamed turn is <see cref="RunAgentTurn"/>, which the host maps over SSE.
/// </summary>
[AppModule("Agents")]
public static partial class AgentsModule {
    /// <summary>The transports of the module's operations: not MCP, and never an agent's own tool.</summary>
    internal const HandlerTransports Transports = HandlerTransports.Rpc | HandlerTransports.Connection;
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

    internal static AgentSessionView From(Abstractions.Agents.AgentSession session) {
        return new AgentSessionView { Id = session.Id, Agent = session.Agent, Title = session.Title, CreatedAt = session.CreatedAt };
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
[Handler("agents.sessions.create", Transports = AgentsModule.Transports)]
[RequireAuthenticated]
[Description("Opens a session with an agent.")]
public sealed class CreateAgentSessionHandler(AgentSessions sessions)
    : IHandler<CreateAgentSession, Result<AgentSessionView>> {
    /// <inheritdoc />
    public async ValueTask<Result<AgentSessionView>> HandleAsync(CreateAgentSession command, CancellationToken ct) {
        var created = await sessions.CreateAsync(command.Agent, command.Title, ct);
        return created.IsSuccess ? AgentSessionView.From(created.Value!) : created.Error;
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
[Handler("agents.sessions.list", Transports = AgentsModule.Transports)]
[RequireAuthenticated]
public sealed class ListAgentSessionsHandler(AgentSessions sessions) : IHandler<ListAgentSessions, Result<AgentSessionList>> {
    /// <inheritdoc />
    public async ValueTask<Result<AgentSessionList>> HandleAsync(ListAgentSessions query, CancellationToken ct) {
        var listed = await sessions.ListAsync(ct);
        if (!listed.IsSuccess)
            return listed.Error;
        return new AgentSessionList {
            Sessions = listed.Value!.Select(AgentSessionView.From).ToArray(),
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
[Handler("agents.sessions.delete", Transports = AgentsModule.Transports)]
[RequireAuthenticated]
public sealed class DeleteAgentSessionHandler(AgentSessions sessions) : IHandler<DeleteAgentSession, Result<Unit>> {
    /// <inheritdoc />
    public ValueTask<Result<Unit>> HandleAsync(DeleteAgentSession command, CancellationToken ct) {
        return sessions.DeleteAsync(command.SessionId, ct);
    }
}

/// <summary>Answers an approval a turn waits for.</summary>
public sealed record AnswerAgentApproval : ICommand {
    /// <summary>The session's id.</summary>
    [Required, StringLength(64)]
    public required string SessionId { get; init; }

    /// <summary>The tool call the approval is for, its id exactly as the turn's item gave it (it can be long).</summary>
    [Required, StringLength(8192)]
    public required string ToolCallId { get; init; }

    /// <summary>Whether the user approves the call.</summary>
    public required bool Approve { get; init; }

    /// <summary>The user's reason for declining, which the model reads; <see langword="null"/> for none.</summary>
    [StringLength(2000)]
    public string? Reason { get; init; }
}

/// <summary>Answers an approval one of the signed-in user's turns waits for.</summary>
[Handler("agents.approvals.answer", Transports = AgentsModule.Transports)]
[RequireAuthenticated]
public sealed class AnswerAgentApprovalHandler(AgentSessions sessions) : IHandler<AnswerAgentApproval, Result<Unit>> {
    /// <inheritdoc />
    public ValueTask<Result<Unit>> HandleAsync(AnswerAgentApproval command, CancellationToken ct) {
        return sessions.AnswerApprovalAsync(command.SessionId, command.ToolCallId, command.Approve, command.Reason, ct);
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
[Handler("agents.models.list", Transports = AgentsModule.Transports)]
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

/// <summary>Sends a message to one of the signed-in user's sessions and streams the turn.</summary>
public sealed record AgentTurnRequest : ICommand {
    /// <summary>The session's id.</summary>
    [Required, StringLength(64)]
    public required string SessionId { get; init; }

    /// <summary>The user's message.</summary>
    [Required, StringLength(100_000, MinimumLength = 1)]
    public required string Message { get; init; }
}

/// <summary>
/// The streamed turn (ADR-0207): a stream handler, mapped by the host over SSE with
/// <c>ElarionHttpResults.ToStreamResult&lt;AgentTurnRequest, AgentTurnItem&gt;</c>. Closing the stream aborts the turn.
/// </summary>
[RequireAuthenticated]
public sealed class RunAgentTurn(AgentSessions sessions) : IStreamHandler<AgentTurnRequest, AgentTurnItem> {
    /// <inheritdoc />
    public ValueTask<Result<IAsyncEnumerable<AgentTurnItem>>> HandleAsync(AgentTurnRequest request, CancellationToken ct) {
        return sessions.RunTurnAsync(request.SessionId, request.Message, ct);
    }
}
