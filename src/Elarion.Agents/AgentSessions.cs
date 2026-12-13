using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Elarion.Abstractions;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Agents;

/// <summary>
/// The signed-in user's agent sessions (ADR-0207): open, list, delete, run a turn, answer an approval. Every call
/// checks first that the session belongs to the user and the tenant; another user's session is not found.
/// </summary>
/// <remarks>The <c>agents.*</c> operations call it; an application may inject it in its own handlers.</remarks>
public sealed class AgentSessions(
    IAgentSessionStore store,
    AgentTurnHost host,
    AgentToolCatalog catalog,
    AgentModelCatalog models,
    AgentsOptions options,
    ICurrentUser user,
    AgentCaller caller,
    TimeProvider time,
    ILogger<AgentSessions> logger,
    ITenantContext? tenant = null,
    IHostEnvironment? environment = null) {
    /// <summary>The error code of a session that does not exist or is not the caller's.</summary>
    public const string SessionNotFound = "agents.session_not_found";

    /// <summary>The error code of an agent the application does not define.</summary>
    public const string AgentNotFound = "agents.agent_not_found";

    /// <summary>The error code of a turn sent while the session's previous turn still runs.</summary>
    public const string TurnRunning = "agents.turn_running";

    /// <summary>The error code of an approval that does not wait (answered, expired, or its turn ended).</summary>
    public const string ApprovalNotFound = "agents.approval_not_found";

    /// <summary>The code of a session refused because its agent's model cannot call tools.</summary>
    public const string ModelWithoutTools = "agents.model_without_tools";

    /// <summary>The agents the application defines.</summary>
    public IReadOnlyCollection<AgentDefinition> Agents => options.Agents.Values;

    /// <summary>Opens a session with an agent, owned by the signed-in user.</summary>
    /// <param name="agent">The agent's name.</param>
    /// <param name="title">A title, or <see langword="null"/>.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<AgentSession>> CreateAsync(string agent, string? title, CancellationToken ct) {
        if (!user.IsAuthenticated)
            return AppError.Unauthorized("Sign in to use an agent.");
        if (!options.Agents.TryGetValue(agent, out var definition))
            return AppError.NotFound($"There is no agent named '{agent}'.", AgentNotFound);
        if (await RefuseModelAsync(definition, ct).ConfigureAwait(false) is { } refused)
            return refused;

        var session = new AgentSession {
            // Unguessable: the id is a capability the owner check backs, never the only gate (csharp.instructions).
            Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            OwnerId = user.UserId,
            TenantId = tenant?.TenantId,
            Agent = agent,
            Title = title,
            CreatedAt = time.GetUtcNow()
        };
        await store.CreateAsync(session, ct).ConfigureAwait(false);
        return session;
    }

    /// <summary>Lists the signed-in user's sessions in the current tenant, newest first.</summary>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<IReadOnlyList<AgentSession>>> ListAsync(CancellationToken ct) {
        if (!user.IsAuthenticated)
            return AppError.Unauthorized("Sign in to use an agent.");
        var sessions = await store.ListAsync(user.UserId, tenant?.TenantId, ct).ConfigureAwait(false);
        return Result<IReadOnlyList<AgentSession>>.Success(sessions);
    }

    /// <summary>Returns one of the signed-in user's sessions.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<AgentSession>> GetAsync(string sessionId, CancellationToken ct) {
        if (!user.IsAuthenticated)
            return AppError.Unauthorized("Sign in to use an agent.");
        var session = await store.FindAsync(sessionId, ct).ConfigureAwait(false);
        return session is not null && Owns(session)
            ? session
            : AppError.NotFound("There is no such session.", SessionNotFound);
    }

    /// <summary>Deletes one of the signed-in user's sessions and everything the runtime kept for it.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<Unit>> DeleteAsync(string sessionId, CancellationToken ct) {
        var found = await GetAsync(sessionId, ct).ConfigureAwait(false);
        if (!found.IsSuccess)
            return found.Error;

        await host.Runtime.ForgetSessionAsync(sessionId, ct).ConfigureAwait(false);
        await store.DeleteAsync(sessionId, ct).ConfigureAwait(false);
        return Unit.Value;
    }

    /// <summary>Answers an approval a turn of one of the signed-in user's sessions waits for.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="toolCallId">The tool call the approval is for.</param>
    /// <param name="approve">Whether the user approves.</param>
    /// <param name="reason">The user's reason for declining, or <see langword="null"/>.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<Unit>> AnswerApprovalAsync(string sessionId, string toolCallId, bool approve,
        string? reason, CancellationToken ct) {
        var found = await GetAsync(sessionId, ct).ConfigureAwait(false);
        if (!found.IsSuccess)
            return found.Error;

        var answer = new AgentApprovalAnswer(approve ? AgentApprovalOutcome.Approved : AgentApprovalOutcome.Declined, reason);
        return host.Approvals.TryAnswer(sessionId, toolCallId, answer)
            ? Unit.Value
            : AppError.NotFound(
                "No approval waits for that tool call on this node: it was answered, it timed out, its turn ended, or " +
                "the turn runs on another node. A session's turns and the answers to its approvals must reach the " +
                "same node.", ApprovalNotFound);
    }

    /// <summary>
    /// Runs a turn of one of the signed-in user's sessions and streams its items, ending with exactly one
    /// <see cref="AgentTurnEnded"/> or <see cref="AgentTurnFailed"/>. Stopping the enumeration aborts the turn and drops
    /// its pending approvals.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="message">The user's message.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<IAsyncEnumerable<AgentTurnItem>>> RunTurnAsync(string sessionId, string message,
        CancellationToken ct) {
        var found = await GetAsync(sessionId, ct).ConfigureAwait(false);
        if (!found.IsSuccess)
            return found.Error;

        var session = found.Value!;
        if (!options.Agents.TryGetValue(session.Agent, out var agent))
            return AppError.NotFound($"The session's agent '{session.Agent}' is no longer defined.", AgentNotFound);
        // A running turn refuses the next one here; the session is taken only when the stream is read, so a result
        // nobody enumerates holds nothing (Stream settles a race between two starts).
        if (host.IsRunning(sessionId))
            return AppError.Conflict("The session's previous turn still runs.", TurnRunning);

        var turn = await PrepareAsync(session, agent, message, ct).ConfigureAwait(false);
        if (turn.Turn.Model.SupportsTools is false)
            return ModelRefusal(turn.Turn.Model.Name);
        return Result<IAsyncEnumerable<AgentTurnItem>>.Success(Stream(turn.Turn, turn.Items, sessionId));
    }

    // A model the endpoint says cannot call tools cannot run an agent, whose every tool would go unused: the user learns
    // it when opening the session, not from a reply that ignores their request. An endpoint that does not say is trusted.
    private async ValueTask<AppError?> RefuseModelAsync(AgentDefinition agent, CancellationToken ct) {
        var model = await models.ResolveAsync(agent.Model ?? options.DefaultModel, ct).ConfigureAwait(false);
        return model.SupportsTools is false ? ModelRefusal(model.Name) : null;
    }

    private static AppError ModelRefusal(string model) {
        return AppError.BusinessRule(
            $"The agent's model '{model}' cannot call tools, so it cannot use the application's operations.",
            ModelWithoutTools);
    }

    private async ValueTask<(AgentTurn Turn, Channel<AgentTurnItem> Items)> PrepareAsync(AgentSession session,
        AgentDefinition agent, string message, CancellationToken ct) {
        var principal = caller.Principal;
        var context = new AgentHeaderContext { User = principal, SessionId = session.Id, Agent = agent.Name };
        var endpoint = options.ModelEndpoint;
        if (endpoint.BaseUrl is not { } baseUrl)
            throw new InvalidOperationException(
                "The agents have no model endpoint: set AgentsOptions.ModelEndpoint.BaseUrl with UseAgents.");

        var servers = new List<AgentMcpServer>();
        foreach (var (name, tools) in agent.McpTools) {
            if (!options.McpServers.TryGetValue(name, out var server) || server.Url is null)
                throw new InvalidOperationException(
                    $"Agent '{agent.Name}' names the remote MCP server '{name}', which has no URL in AgentsOptions.McpServers.");
            servers.Add(new AgentMcpServer {
                Name = name, Url = server.Url, Headers = Merge(server.Headers, server.SessionHeaders?.Invoke(context)),
                Tools = tools
            });
        }

        var items = Channel.CreateUnbounded<AgentTurnItem>(new UnboundedChannelOptions { SingleReader = true });
        var turn = new AgentTurn(host, items.Writer) {
            Session = session,
            Agent = agent,
            Message = message,
            User = principal,
            Tools = catalog.For(agent),
            SystemPrompt = AgentPrompt.Compose(options.BasePrompt, agent.Instructions),
            Model = await models.ResolveAsync(agent.Model ?? options.DefaultModel, ct).ConfigureAwait(false),
            Endpoint = new AgentEndpoint {
                BaseUrl = baseUrl, ApiKey = endpoint.ApiKey,
                Headers = Merge(endpoint.Headers, endpoint.SessionHeaders?.Invoke(context))
            },
            McpServers = servers,
            Skills = agent.Skills
                .Select(folder => Path.GetFullPath(folder, environment?.ContentRootPath ?? AppContext.BaseDirectory))
                .ToArray()
        };
        return (turn, items);
    }

    private async IAsyncEnumerable<AgentTurnItem> Stream(AgentTurn turn, Channel<AgentTurnItem> items, string sessionId,
        [EnumeratorCancellation] CancellationToken ct = default) {
        if (!host.TryBegin(sessionId)) {
            yield return new AgentTurnFailed { Code = TurnRunning, Message = "The session's previous turn still runs." };
            yield break;
        }

        using var abort = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = RunAsync(turn, items.Writer, abort.Token);
        try {
            await foreach (var item in items.Reader.ReadAllAsync(ct).ConfigureAwait(false)) {
                yield return item;
                if (item.EndsTurn)
                    break;
            }
        }
        finally {
            // The consumer went away or the turn ended: abort what still runs (pending approvals see the cancellation and
            // are dropped), then wait for the runtime to let go of the session before the next turn may start.
            await abort.CancelAsync().ConfigureAwait(false);
            try {
                await running.ConfigureAwait(false);
            }
            finally {
                host.End(sessionId);
            }
        }
    }

    private async Task RunAsync(AgentTurn turn, ChannelWriter<AgentTurnItem> writer, CancellationToken ct) {
        try {
            await host.Runtime.RunTurnAsync(turn, ct).ConfigureAwait(false);
            if (!turn.HasEnded && !ct.IsCancellationRequested)
                turn.Emit(new AgentTurnFailed { Code = "agent.failed", Message = "The turn ended without an answer." });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // Aborted by the consumer: nobody reads the end item.
        }
        catch (Exception ex) {
            logger.LogError(ex, "Turn of agent session {SessionId} failed", turn.Session.Id);
            turn.Emit(new AgentTurnFailed { Code = "agent.failed", Message = "The turn failed." });
        }
        finally {
            writer.TryComplete();
        }
    }

    private bool Owns(AgentSession session) {
        return string.Equals(session.OwnerId, user.UserId, StringComparison.Ordinal) &&
               string.Equals(session.TenantId, tenant?.TenantId, StringComparison.Ordinal);
    }

    private static Dictionary<string, string> Merge(IDictionary<string, string> fixedHeaders,
        IReadOnlyDictionary<string, string>? sessionHeaders) {
        var headers = new Dictionary<string, string>(fixedHeaders, StringComparer.OrdinalIgnoreCase);
        if (sessionHeaders is not null)
            foreach (var (name, value) in sessionHeaders)
                headers[name] = value;
        return headers;
    }
}
