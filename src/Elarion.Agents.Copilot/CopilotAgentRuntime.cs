using System.Collections.Concurrent;
using System.Text;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Serialization;
using Microsoft.Copilot;
using SessionFsSetProviderConventions = Microsoft.Copilot.Rpc.SessionFsSetProviderConventions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Elarion.Agents.Copilot;

/// <summary>
/// The agent runtime over <c>Microsoft.Copilot.SDK</c> (ADR-0207): one runtime per host, shared by every user's
/// sessions, each session bound to the turn that is open on it.
/// </summary>
/// <remarks>
/// <para>
/// The runtime is started on the first turn and supervised: a call that finds the connection lost, or a health check
/// that gets no answer while a turn is open, fails the open turns with <see cref="AgentTurnFailed"/> (code
/// <see cref="RuntimeLost"/>), and the next turn starts a new runtime, which resumes the session from the
/// application's <see cref="IAgentSessionStore"/>.
/// </para>
/// <para>
/// A session's state never lives on the runtime's disk: the client routes it to the store through
/// <see cref="AgentSessionFsProvider"/>. The system prompt is always replaced by the turn's own; the model endpoint is
/// the runtime's only provider, its own model service is off, and the runtime's built-in tools are not offered, except
/// the skill tool for an agent that names skill folders.
/// </para>
/// </remarks>
public sealed class CopilotAgentRuntime : IAgentRuntime, IAsyncDisposable {
    /// <summary>The code of a turn that failed because the runtime stopped answering.</summary>
    public const string RuntimeLost = "agent.runtime_lost";

    /// <summary>The code of a turn whose session the runtime could not open or resume.</summary>
    public const string SessionUnavailable = "agent.session_unavailable";

    internal const string ProviderName = "endpoint";
    internal const string SessionStatePath = "/session-state";
    internal const string WorkingDirectory = "/workspace";
    private static readonly TimeSpan AbortGrace = TimeSpan.FromSeconds(10);

    private readonly CopilotAgentOptions _options;
    private readonly IAgentSessionStore _store;
    private readonly IElarionJsonSerialization _json;
    private readonly ILogger<CopilotAgentRuntime> _logger;
    private readonly string _baseDirectory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, CopilotSessionBinding> _bindings = new(StringComparer.Ordinal);
    private RuntimeClient? _client;
    private int _openTurns;
    private bool _disposed;

    /// <summary>Creates the runtime; nothing starts until the first turn.</summary>
    /// <param name="options">The runtime's options.</param>
    /// <param name="store">The session store the runtime's session state goes to.</param>
    /// <param name="json">The application's JSON options, for the tools' arguments.</param>
    /// <param name="logger">The runtime's logger.</param>
    /// <param name="contentRoot">The directory a relative <see cref="CopilotAgentOptions.BaseDirectory"/> is under.</param>
    public CopilotAgentRuntime(CopilotAgentOptions options, IAgentSessionStore store, IElarionJsonSerialization json,
        ILogger<CopilotAgentRuntime> logger, string contentRoot) {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(contentRoot);
        _options = options;
        _store = store;
        _json = json;
        _logger = logger;
        _baseDirectory = Path.GetFullPath(options.BaseDirectory, contentRoot);
    }

    /// <summary>How many runtimes this host started; a test reads it to see a restart.</summary>
    internal int Generation { get; private set; }

    /// <inheritdoc />
    public async Task RunTurnAsync(AgentTurn turn, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(turn);
        var binding = _bindings.GetOrAdd(turn.Session.Id, static _ => new CopilotSessionBinding());
        binding.Begin(turn, ct);
        Interlocked.Increment(ref _openTurns);
        RuntimeClient? client = null;
        try {
            client = await GetClientAsync(ct).ConfigureAwait(false);
            using var lost = client.Lost.Token.Register(static state =>
                ((CopilotSessionBinding)state!).Fail(RuntimeLost, "The agent runtime stopped. Send the message again."), binding);
            CopilotSession session;
            try {
                session = await GetSessionAsync(client, binding, turn, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !client.Lost.IsCancellationRequested) {
                _logger.LogError(ex, "The agent runtime could not open session {SessionId}", turn.Session.Id);
                binding.Fail(SessionUnavailable, "The agent could not open this session.");
                return;
            }

            await session.SendAsync(new MessageOptions { Prompt = turn.Message }, ct).ConfigureAwait(false);
            await binding.Idle.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // The consumer went away: stop the turn in the runtime, and wait for it to settle before the session is
            // bound to another turn.
            await AbortAsync(client, binding, turn.Session.Id).ConfigureAwait(false);
            throw;
        }
        catch (IOException ex) when (client is not null) {
            _logger.LogWarning(ex, "The agent runtime connection was lost during a turn of session {SessionId}",
                turn.Session.Id);
            MarkLost(client);
            binding.Fail(RuntimeLost, "The agent runtime stopped. Send the message again.");
        }
        finally {
            Interlocked.Decrement(ref _openTurns);
            binding.End();
        }
    }

    /// <inheritdoc />
    public async ValueTask ForgetSessionAsync(string sessionId, CancellationToken ct) {
        _bindings.TryRemove(sessionId, out _);
        var client = Volatile.Read(ref _client);
        if (client is null)
            return;
        if (client.Sessions.TryRemove(sessionId, out var live))
            await DisposeQuietlyAsync(live.Session).ConfigureAwait(false);
        try {
            await client.Client.DeleteSessionAsync(sessionId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) {
            // The runtime may not know the session (it ran on another runtime); its state is the store's, deleted next.
            _logger.LogDebug(ex, "The agent runtime did not delete session {SessionId}", sessionId);
        }
    }

    /// <summary>Stops the runtime.</summary>
    public async ValueTask DisposeAsync() {
        await _gate.WaitAsync().ConfigureAwait(false);
        try {
            _disposed = true;
            if (Interlocked.Exchange(ref _client, null) is { } client)
                await client.DisposeAsync().ConfigureAwait(false);
        }
        finally {
            _gate.Release();
        }
    }

    private async Task<RuntimeClient> GetClientAsync(CancellationToken ct) {
        if (Volatile.Read(ref _client) is { Lost.IsCancellationRequested: false } current)
            return current;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_client is { Lost.IsCancellationRequested: false } started)
                return started;

            var client = new CopilotClient(ClientOptions());
            try {
                await client.StartAsync(ct).ConfigureAwait(false);
            }
            catch {
                await DisposeQuietlyAsync(client).ConfigureAwait(false);
                throw;
            }

            Generation++;
            var runtime = new RuntimeClient(client);
            _ = SuperviseAsync(runtime);
            Volatile.Write(ref _client, runtime);
            _logger.LogInformation("Started agent runtime {Generation} ({Connection})", Generation, _options.Connection);
            return runtime;
        }
        finally {
            _gate.Release();
        }
    }

    private async Task<CopilotSession> GetSessionAsync(RuntimeClient client, CopilotSessionBinding binding,
        AgentTurn turn, CancellationToken ct) {
        var signature = Signature(turn);
        if (client.Sessions.TryGetValue(turn.Session.Id, out var live)) {
            if (live.Signature == signature)
                return live.Session;
            // The turn needs other options (headers, tools, model, prompt): reopen the session with them.
            client.Sessions.TryRemove(turn.Session.Id, out _);
            await DisposeQuietlyAsync(live.Session).ConfigureAwait(false);
        }

        var tools = turn.Tools.Select(tool => (AIFunctionDeclaration)new OperationToolFunction(tool, binding, _json.Options))
            .ToList();
        var stored = await _store.Of(turn.Session).ListFilesAsync(turn.Session.Id, SessionStatePath.Trim('/'), ct).ConfigureAwait(false);
        CopilotSession session;
        if (stored.Count == 0) {
            var create = new CreateSessionOptions { SessionId = turn.Session.Id };
            Fill(create, turn, binding, tools);
            session = await client.Client.CreateSessionAsync(create, ct).ConfigureAwait(false);
        }
        else {
            var resume = new ResumeSessionOptions();
            Fill(resume, turn, binding, tools);
            session = await client.Client.ResumeSessionAsync(turn.Session.Id, resume, ct).ConfigureAwait(false);
        }

        client.Sessions[turn.Session.Id] = new LiveSession(session, signature);
        return session;
    }

    private void Fill(SessionOptionsBase options, AgentTurn turn, CopilotSessionBinding binding,
        List<AIFunctionDeclaration> tools) {
        var available = new List<string> { "custom:*" };
        Dictionary<string, McpServerConfig>? servers = null;
        foreach (var server in turn.McpServers) {
            servers ??= new Dictionary<string, McpServerConfig>(StringComparer.Ordinal);
            servers[server.Name] = new McpHttpServerConfig {
                Url = server.Url.ToString(), Headers = new Dictionary<string, string>(server.Headers), Tools = [.. server.Tools]
            };
            // The runtime names a server's tool "<server>-<tool>"; "mcp:*" lets every server's own list decide.
            if (server.Tools.Contains("*"))
                available.Add("mcp:*");
            else
                available.AddRange(server.Tools.Select(tool => $"mcp:{server.Name}-{tool}"));
        }

        if (turn.Skills.Count > 0)
            available.Add("builtin:skill");
        if (turn.Agent.AsksQuestions)
            available.Add("builtin:ask_user");

        options.Model = $"{ProviderName}/{turn.Model.Name}";
        options.GitHub = new SessionGitHubOptions { Capi = new CapiSessionOptions { Enabled = false } };
        options.Inference = new SessionInferenceOptions {
            DefaultProvider = ProviderName,
            Providers = [
                new NamedProviderConfig {
                    Name = ProviderName, Type = _options.EndpointType,
                    BaseUrl = turn.Endpoint.BaseUrl.ToString().TrimEnd('/'), ApiKey = turn.Endpoint.ApiKey,
                    Headers = new Dictionary<string, string>(turn.Endpoint.Headers)
                }
            ],
            Models = turn.Model.Limits is { } limits
                ? [
                    new ProviderModelConfig {
                        Id = turn.Model.Name, Provider = ProviderName, MaxContextWindowTokens = limits.ContextTokens,
                        MaxOutputTokens = limits.MaxOutputTokens
                    }
                ]
                : null
        };
        options.SystemMessage = new SystemMessageConfig { Mode = SystemMessageMode.Replace, Content = turn.SystemPrompt };
        options.Tools = new SessionToolOptions { Definitions = tools, AvailableTools = available };
        if (servers is not null)
            options.Mcp = new SessionMcpOptions { Servers = servers };
        options.Skills = turn.Skills.Count > 0
            ? new SessionSkillOptions { Directories = [.. turn.Skills], Enabled = true }
            : new SessionSkillOptions { Enabled = false };
        options.Permissions = new SessionPermissionOptions { OnRequest = binding.OnPermissionAsync };
        options.Events = new SessionEventOptions { Streaming = true, OnEvent = binding.OnEvent };
        // Questions are input_required interrupts (ADR-0211): ask_user's choices and its form, and a remote MCP
        // server's elicitation, all wait for the next run's resume. Without them the elicitation handler declines.
        options.Interaction = new SessionInteractionOptions {
            OnUserInputRequest = turn.Agent.AsksQuestions ? binding.OnUserInputAsync : null,
            OnElicitationRequest = binding.OnElicitationAsync
        };
        options.State = new SessionStateOptions {
            CreateSessionFsProvider = session => new AgentSessionFsProvider(_store.Of(turn.Session), session.SessionId)
        };
    }

    // What a session is opened with that a later turn may change; a different signature reopens the session.
    private static string Signature(AgentTurn turn) {
        var text = new StringBuilder()
            .Append(turn.Model.Name).Append('|').Append(turn.Model.Limits).Append('|')
            .Append(turn.SystemPrompt).Append('|').Append(turn.Endpoint.BaseUrl).Append('|').Append(turn.Endpoint.ApiKey)
            .Append('|');
        foreach (var (name, value) in turn.Endpoint.Headers.OrderBy(static h => h.Key, StringComparer.Ordinal))
            text.Append(name).Append('=').Append(value).Append(';');
        foreach (var tool in turn.Tools)
            text.Append(tool.Name).Append(',');
        foreach (var server in turn.McpServers) {
            text.Append('|').Append(server.Name).Append('@').Append(server.Url).Append(':')
                .AppendJoin(',', server.Tools).Append(':');
            foreach (var (name, value) in server.Headers.OrderBy(static h => h.Key, StringComparer.Ordinal))
                text.Append(name).Append('=').Append(value).Append(';');
        }

        return text.Append('|').AppendJoin(',', turn.Skills).Append('|').Append(turn.Agent.AsksQuestions).ToString();
    }

    private CopilotClientOptions ClientOptions() {
        Directory.CreateDirectory(_baseDirectory);
        var runtime = _options.Connection switch {
            AgentRuntimeConnection.InProcess => (RuntimeConnection)RuntimeConnection.ForInProcess(_baseDirectory, null),
            AgentRuntimeConnection.Tcp => RuntimeConnection.ForTcp(
                _options.TcpHost ?? throw new InvalidOperationException("CopilotAgentOptions.TcpHost is required for a TCP runtime."),
                _options.TcpPort ?? throw new InvalidOperationException("CopilotAgentOptions.TcpPort is required for a TCP runtime."),
                _options.TcpConnectionToken),
            _ => RuntimeConnection.ForSpawnedStdio(_options.RuntimePath, null, ChildEnvironment(),
                Path.Combine(_baseDirectory, "home"), _baseDirectory, null)
        };
        return new CopilotClientOptions {
            Mode = CopilotClientMode.Empty,
            Runtime = runtime,
            GitHub = new ClientGitHubOptions { UseLoggedInUser = false },
            SessionFs = new SessionFsConfig {
                InitialWorkingDirectory = WorkingDirectory, SessionStatePath = SessionStatePath,
                Conventions = SessionFsSetProviderConventions.Posix
            },
            Observability = new ClientObservabilityOptions { Logger = _logger }
        };
    }

    // The child gets what a process needs to run and to reach the network as the host does, a home of its own, and
    // what the application adds; nothing else of the host's environment (its secrets included).
    private Dictionary<string, string> ChildEnvironment() {
        var home = Path.Combine(_baseDirectory, "home");
        var temporary = Path.Combine(home, "tmp");
        Directory.CreateDirectory(temporary);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal) {
            ["PATH"] = System.Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin",
            ["HOME"] = home,
            ["USERPROFILE"] = home,
            ["TMPDIR"] = temporary,
            ["TEMP"] = temporary,
            ["TMP"] = temporary
        };
        foreach (var name in new[] {
                     "HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY", "https_proxy", "http_proxy", "no_proxy", "SystemRoot",
                     "COPILOT_CLI_PATH"
                 })
            if (System.Environment.GetEnvironmentVariable(name) is { } value)
                environment[name] = value;
        foreach (var (name, value) in _options.Environment)
            environment[name] = value;
        return environment;
    }

    private async Task SuperviseAsync(RuntimeClient client) {
        try {
            while (!client.Lost.IsCancellationRequested) {
                await Task.Delay(_options.HealthCheckInterval, client.Lost.Token).ConfigureAwait(false);
                if (Volatile.Read(ref _openTurns) == 0)
                    continue;

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(client.Lost.Token);
                timeout.CancelAfter(_options.HealthCheckInterval * 2);
                try {
                    await client.Client.PingAsync("elarion", timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!client.Lost.IsCancellationRequested) {
                    _logger.LogWarning(ex, "The agent runtime did not answer its health check");
                    MarkLost(client);
                }
            }
        }
        catch (OperationCanceledException) {
            // Lost or disposed.
        }
    }

    private void MarkLost(RuntimeClient client) {
        if (client.Lost.IsCancellationRequested)
            return;
        Interlocked.CompareExchange(ref _client, null, client);
        client.Lost.Cancel();
        _ = client.DisposeAsync().AsTask();
    }

    private async Task AbortAsync(RuntimeClient? client, CopilotSessionBinding binding, string sessionId) {
        if (client is null || !client.Sessions.TryGetValue(sessionId, out var live))
            return;
        try {
            using var grace = new CancellationTokenSource(AbortGrace);
            await live.Session.AbortAsync(grace.Token).ConfigureAwait(false);
            await binding.Idle.WaitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (Exception ex) {
            // The runtime did not settle: drop the session, so the next turn resumes it from the store.
            _logger.LogWarning(ex, "Aborting a turn of agent session {SessionId} did not settle", sessionId);
            if (client.Sessions.TryRemove(sessionId, out var dropped))
                await DisposeQuietlyAsync(dropped.Session).ConfigureAwait(false);
        }
    }

    private static async Task DisposeQuietlyAsync(IAsyncDisposable disposable) {
        try {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception) {
            // A dead runtime cannot close what it held; nothing more to do.
        }
    }

    private sealed record LiveSession(CopilotSession Session, string Signature);

    private sealed class RuntimeClient(CopilotClient client) : IAsyncDisposable {
        public CopilotClient Client { get; } = client;

        public ConcurrentDictionary<string, LiveSession> Sessions { get; } = new(StringComparer.Ordinal);

        public CancellationTokenSource Lost { get; } = new();

        public async ValueTask DisposeAsync() {
            if (!Lost.IsCancellationRequested)
                await Lost.CancelAsync().ConfigureAwait(false);
            foreach (var live in Sessions.Values)
                await DisposeQuietlyAsync(live.Session).ConfigureAwait(false);
            Sessions.Clear();
            try {
                await Client.StopAsync().ConfigureAwait(false);
            }
            catch (Exception) {
                try {
                    await Client.ForceStopAsync().ConfigureAwait(false);
                }
                catch (Exception) {
                    // The process is gone already.
                }
            }

            await DisposeQuietlyAsync(Client).ConfigureAwait(false);
        }
    }
}
