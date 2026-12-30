using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using AGUI.Abstractions;
using Elarion.Abstractions;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Stores;
using Microsoft.Extensions.Hosting;

namespace Elarion.Agents;

/// <summary>
/// The signed-in user's agent sessions (ADR-0207, ADR-0211): open, list, read, delete, and run them over AG-UI. Every
/// call checks first that the session belongs to the user and is in the store of the call; another user's session is not found.
/// </summary>
/// <remarks>The <c>agents.*</c> operations call it; an application may inject it in its own handlers.</remarks>
[UsesCapability(ElarionCapability.Agents)]
public sealed class AgentSessions(
    IAgentSessionStore store,
    AgentTurnHost host,
    AgentRuns runs,
    AgentToolCatalog catalog,
    AgentModelCatalog models,
    AgentsOptions options,
    ICurrentUser user,
    AgentCaller caller,
    TimeProvider time,
    IScopeStore? scopeStore = null,
    IHostEnvironment? environment = null) {
    // The store of the call's scope; the parameter's sessions are those of a host with one.
    private readonly string? _key = scopeStore?.Current.Key;
    private readonly IAgentSessionStore _store = scopeStore?.Current.Key is { } key ? store.InStore(key) : store;

    /// <summary>The error code of a call in none of the host's stores, where it keeps several: a session is in one of them.</summary>
    public const string StoreRequired = "agents.store_required";

    /// <summary>The error code of a session that does not exist or is not the caller's.</summary>
    public const string SessionNotFound = "agents.session_not_found";

    /// <summary>The error code of an agent the application does not define.</summary>
    public const string AgentNotFound = "agents.agent_not_found";

    /// <summary>The error code of a turn sent while the session's previous turn still runs.</summary>
    public const string TurnRunning = "agents.turn_running";

    /// <summary>The code of a session refused because its agent's model cannot call tools.</summary>
    public const string ModelWithoutTools = "agents.model_without_tools";

    /// <summary>
    /// A session's owner asked for an access mode above the most its agent allows (ADR-0212).
    /// </summary>
    public const string AccessModeNotAllowed = "agents.access_mode_not_allowed";

    /// <summary>
    /// A tool call that writes, refused because the session is read-only (ADR-0212); the model reads it as the call's
    /// error, so it can tell the user rather than retry.
    /// </summary>
    public const string NoWriteAccess = "agents.no_write_access";

    /// <summary>The agents the application defines.</summary>
    public IReadOnlyCollection<AgentDefinition> Agents => options.Agents.Values;

    /// <summary>Opens a session with an agent, owned by the signed-in user.</summary>
    /// <param name="agent">The agent's name.</param>
    /// <param name="title">A title, or <see langword="null"/>.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<AgentSession>> CreateAsync(string agent, string? title, CancellationToken ct) {
        if (Refuse() is { } refusal)
            return refusal;
        if (!options.Agents.TryGetValue(agent, out var definition))
            return AppError.NotFound($"There is no agent named '{agent}'.", AgentNotFound);
        if (await RefuseModelAsync(definition, ct).ConfigureAwait(false) is { } refused)
            return refused;

        var session = new AgentSession {
            // Unguessable: the id is a capability the owner check backs, never the only gate (csharp.instructions).
            Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            OwnerId = user.UserId,
            Store = _key,
            Agent = agent,
            Title = title,
            CreatedAt = time.GetUtcNow(),
            AccessMode = definition.InitialAccessMode
        };
        await _store.CreateAsync(session, ct).ConfigureAwait(false);
        return session;
    }

    /// <summary>Lists the signed-in user's sessions in the store of the call, newest first.</summary>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<IReadOnlyList<AgentSession>>> ListAsync(CancellationToken ct) {
        if (Refuse() is { } refusal)
            return refusal;
        var sessions = await _store.ListAsync(user.UserId, ct).ConfigureAwait(false);
        return Result<IReadOnlyList<AgentSession>>.Success(sessions);
    }

    /// <summary>Returns one of the signed-in user's sessions.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<AgentSession>> GetAsync(string sessionId, CancellationToken ct) {
        if (Refuse() is { } refusal)
            return refusal;
        var session = await _store.FindAsync(sessionId, ct).ConfigureAwait(false);
        return session is not null && Owns(session)
            ? session
            : AppError.NotFound("There is no such session.", SessionNotFound);
    }

    /// <summary>
    /// Sets how much the agent may do in one of the signed-in user's sessions (ADR-0212), up to the most its agent
    /// allows. It applies to the next tool call, also one of a turn that is running or waits on an approval.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="accessMode">The mode.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<AgentSession>> SetAccessModeAsync(string sessionId, AgentAccessMode accessMode,
        CancellationToken ct) {
        var found = await GetAsync(sessionId, ct).ConfigureAwait(false);
        if (!found.IsSuccess)
            return found.Error;
        var session = found.Value!;
        var highest = MaxAccessMode(session.Agent);
        if (!Enum.IsDefined(accessMode) || accessMode > highest)
            return AppError.Forbidden(
                $"Agent '{session.Agent}' allows at most {Name(highest)}; a session cannot be set to {Name(accessMode)}.",
                AccessModeNotAllowed);

        await _store.SetAccessModeAsync(sessionId, accessMode, ct).ConfigureAwait(false);
        return session with { AccessMode = accessMode };
    }

    /// <summary>The most a session with the agent may be allowed; read-only for an agent no longer defined.</summary>
    /// <param name="agent">The agent's name.</param>
    public AgentAccessMode MaxAccessMode(string agent) {
        return options.Agents.TryGetValue(agent, out var definition) ? definition.MaxAccessMode : AgentAccessMode.ReadOnly;
    }

    /// <summary>
    /// The mode a session's calls go by: the lower of the mode its owner chose and the most its agent allows now. An
    /// application that lowers an agent's ceiling lowers every stored session with it (ADR-0212).
    /// </summary>
    /// <param name="session">The session.</param>
    public AgentAccessMode EffectiveAccessMode(AgentSession session) {
        return Bounded(session.AccessMode, MaxAccessMode(session.Agent));
    }

    internal static AgentAccessMode Bounded(AgentAccessMode chosen, AgentAccessMode ceiling) {
        return chosen <= ceiling ? chosen : ceiling;
    }

    private static string Name(AgentAccessMode mode) {
        return mode switch {
            AgentAccessMode.ReadOnly => "read-only",
            AgentAccessMode.ReadWrite => "read/write",
            _ => mode.ToString()
        };
    }

    /// <summary>Deletes one of the signed-in user's sessions and everything the runtime kept for it.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<Unit>> DeleteAsync(string sessionId, CancellationToken ct) {
        var found = await GetAsync(sessionId, ct).ConfigureAwait(false);
        if (!found.IsSuccess)
            return found.Error;

        if (runs.Find(sessionId) is { } live)
            await runs.CancelAsync(live, AgentRuns.ConsumerLeft).ConfigureAwait(false);
        await host.Runtime.ForgetSessionAsync(sessionId, ct).ConfigureAwait(false);
        await _store.DeleteAsync(sessionId, ct).ConfigureAwait(false);
        return Unit.Value;
    }

    /// <summary>
    /// Reads one of the signed-in user's sessions for a client that reloads it (ADR-0211): its transcript as AG-UI
    /// messages, and the interrupts its turn waits on, which the next run's resume must answer.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<AgentSessionThread>> ReadAsync(string sessionId, CancellationToken ct) {
        var found = await GetAsync(sessionId, ct).ConfigureAwait(false);
        if (!found.IsSuccess)
            return found.Error;

        var messages = await AgentTranscript.ReadAsync(_store, sessionId, ct).ConfigureAwait(false);
        var interrupts = runs.Find(sessionId) is { } live
            ? runs.OpenInterrupts(live).Select(static open => AgentRunEvents.ToJson(AgentRunEvents.Interrupt(open))).ToArray()
            : [];
        return new AgentSessionThread { Session = found.Value!, Messages = messages, Interrupts = interrupts };
    }

    /// <summary>
    /// Runs one of the signed-in user's sessions (ADR-0211): the AG-UI input's thread is the session, and the run
    /// streams AG-UI events. A run that ends on interrupts leaves its turn parked; the next run resumes it.
    /// </summary>
    /// <remarks>
    /// The owner check answers before anything is streamed (FR-010). The server owns the conversation (FR-024): of the
    /// input only the newest user message's text, on a run that resumes nothing, and the resume are read.
    /// </remarks>
    /// <param name="input">The run's input.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<Result<IAsyncEnumerable<BaseEvent>>> RunAsync(RunAgentInput input, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(input);
        var found = await GetAsync(input.ThreadId, ct).ConfigureAwait(false);
        if (!found.IsSuccess)
            return found.Error;

        var session = found.Value!;
        if (!options.Agents.TryGetValue(session.Agent, out var agent))
            return AppError.NotFound($"The session's agent '{session.Agent}' is no longer defined.", AgentNotFound);
        return Result.Success(Run(input, session, agent));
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
            // The second layer of a read-only session (ADR-0212): the model is offered only queries. The first is the
            // refusal when a call runs, which also covers a turn whose tools were set before the mode changed.
            Tools = Bounded(session.AccessMode, agent.MaxAccessMode) >= AgentAccessMode.ReadWrite
                ? catalog.For(agent)
                : catalog.For(agent).Where(static tool => tool.IsQuery).ToArray(),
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

    private async IAsyncEnumerable<BaseEvent> Run(RunAgentInput input, AgentSession session, AgentDefinition agent,
        [EnumeratorCancellation] CancellationToken ct = default) {
        var events = new AgentRunEvents(input.ThreadId, input.RunId);
        yield return events.Started();

        AgentLiveTurn live;
        AGUIUserMessage? userMessage = null;
        var live0 = runs.Find(session.Id);
        if (input.Resume is { Count: > 0 } resume) {
            var resumed = Resume(live0, resume);
            if (!resumed.IsSuccess) {
                yield return events.Error(resumed.Error!.Code!, resumed.Error.Message);
                yield break;
            }

            live = resumed.Value!;
        }
        else {
            if (live0 is not null) {
                yield return runs.OpenInterrupts(live0).Count > 0
                    ? events.Error(AgentRunErrors.InterruptsPending,
                        "The thread waits for answers to its interrupts; resume them before sending a message.")
                    : events.Error(TurnRunning, "The session's previous turn still runs.");
                yield break;
            }

            var message = AgentRunInput.Message(input);
            if (!message.IsSuccess) {
                yield return events.Error(message.Error!.Code!, message.Error.Message);
                yield break;
            }

            var (text, messageId) = message.Value;
            var prepared = await PrepareAsync(session, agent, text, ct).ConfigureAwait(false);
            if (prepared.Turn.Model.SupportsTools is false) {
                var refused = ModelRefusal(prepared.Turn.Model.Name);
                yield return events.Error(refused.Code!, refused.Message);
                yield break;
            }

            var started = runs.Start(prepared.Turn, prepared.Items, OwnerKey());
            if (!started.IsSuccess) {
                yield return events.Error(started.Error!.Code!, started.Error.Message);
                yield break;
            }

            live = started.Value!;
            userMessage = new AGUIUserMessage { Id = messageId, Content = new AGUIContent(text) };
        }

        // From here the run reads the turn. It ends when the turn ends, or once every tool call of the model's message
        // is finished or waits for the user (FR-022); a consumer that leaves before either cancels the turn (FR-012), and
        // so does a failure, the user's message failing to reach the transcript included: no turn is left without a
        // reader.
        var settled = false;
        try {
            if (userMessage is not null)
                await AgentTranscript.AppendAsync(_store, session.Id, [userMessage], ct).ConfigureAwait(false);

            var reader = live.Items;
            var ended = false;
            while (!ended && await reader.WaitToReadAsync(ct).ConfigureAwait(false)) {
                while (reader.TryRead(out var item)) {
                    runs.Track(live, item);
                    foreach (var e in events.Map(item))
                        yield return e;
                    if (item.EndsTurn) {
                        ended = true;
                        break;
                    }
                }

                await AgentTranscript.AppendAsync(_store, session.Id, events.TakeCompleted(), CancellationToken.None)
                    .ConfigureAwait(false);
                if (!ended && AgentRuns.Settled(live))
                    break;
            }

            foreach (var e in events.CloseText())
                yield return e;
            await AgentTranscript.AppendAsync(_store, session.Id, events.TakeCompleted(), CancellationToken.None)
                .ConfigureAwait(false);

            if (ended) {
                settled = true;
                runs.Forget(live);
                if (!events.Failed)
                    yield return events.Finished([]);
            }
            else if (AgentRuns.Settled(live)) {
                settled = true;
                runs.Park(live);
                yield return events.Finished(runs.OpenInterrupts(live));
            }
            else {
                // The items ended without an end item: the turn was cancelled under this run (an interrupt expired, or
                // the host stops).
                settled = true;
                await runs.WhenClosedAsync(session.Id).ConfigureAwait(false);
                yield return live.CancelCode == AgentRuns.InterruptExpired
                    ? events.Error(AgentRuns.InterruptExpired, "An interrupt expired; the turn was cancelled.")
                    : events.Error(live.CancelCode ?? AgentRuns.HostStopping, "The turn was cancelled.");
            }
        }
        finally {
            if (!settled)
                await runs.CancelAsync(live, AgentRuns.ConsumerLeft).ConfigureAwait(false);
        }
    }

    // A resume (FR-022, FR-025, FR-026): checked whole against the open interrupts before anything acts.
    private Result<AgentLiveTurn> Resume(AgentLiveTurn? live, IList<AGUIResume> resume) {
        var open = live is null ? [] : runs.OpenInterrupts(live);
        if (live is null || open.Count == 0)
            return AppError.Conflict("The thread has no open interrupt; nothing is resumed.", AgentRunErrors.NothingToResume);

        var checkedAnswers = AgentRunInput.CheckResume(open, resume, time.GetUtcNow());
        if (!checkedAnswers.IsSuccess) {
            if (checkedAnswers.Error!.Code == AgentRuns.InterruptExpired)
                _ = runs.CancelAsync(live, AgentRuns.InterruptExpired);
            return checkedAnswers.Error;
        }

        if (!runs.TryAttach(live))
            return AppError.Conflict("Another run reads this thread's turn.", AgentRunErrors.RunAttached);
        // What runs after the answers runs for the request that gave them: the same user (the session is theirs), with
        // the claims they hold now, not those of the request that started the turn, which may be long gone (FR-009).
        live.Turn.ActFor(caller.Principal);
        runs.Answer(live, checkedAnswers.Value!);
        return live;
    }

    private AppError? Refuse() {
        if (!user.IsAuthenticated)
            return AppError.Unauthorized("Sign in to use an agent.");
        return scopeStore?.Current.Kind is StoreScopeKind.None or StoreScopeKind.Own
            ? AppError.Forbidden("An agent's session is in one of the application's stores, and the call is in none of them.", StoreRequired)
            : null;
    }

    private string OwnerKey() {
        return $"{_key}\n{user.UserId}";
    }

    private bool Owns(AgentSession session) {
        return string.Equals(session.OwnerId, user.UserId, StringComparison.Ordinal);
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
