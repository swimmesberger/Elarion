namespace Elarion.Agents.Copilot;

/// <summary>How the host talks to the agent runtime (ADR-0207).</summary>
public enum AgentRuntimeConnection {
    /// <summary>
    /// The default: the host starts the runtime as a child process and talks to it over its standard input and output.
    /// The supervisor notices a lost connection, fails the open turns and starts a new process for the next turn.
    /// </summary>
    Spawned,

    /// <summary>The runtime runs inside the host's process, from the library the runtime bundle ships.</summary>
    InProcess,

    /// <summary>The host connects to a runtime that already runs, at <see cref="CopilotAgentOptions.TcpHost"/>.</summary>
    Tcp
}

/// <summary>The agent runtime's options (ADR-0207), set with <c>UseCopilotAgentRuntime</c>.</summary>
public sealed class CopilotAgentOptions {
    /// <summary>How the host talks to the runtime; <see cref="AgentRuntimeConnection.Spawned"/> by default.</summary>
    public AgentRuntimeConnection Connection { get; set; } = AgentRuntimeConnection.Spawned;

    /// <summary>
    /// The runtime executable for a spawned runtime, or <see langword="null"/> for the one the build put under
    /// <c>runtimes/&lt;rid&gt;/native</c> (or the <c>COPILOT_CLI_PATH</c> environment variable).
    /// </summary>
    public string? RuntimePath { get; set; }

    /// <summary>
    /// The runtime's own directory (its configuration and logs; never a session's state, which goes to the
    /// application's <c>IAgentSessionStore</c>), relative to the content root. <c>agent-runtime</c> by default.
    /// </summary>
    public string BaseDirectory { get; set; } = "agent-runtime";

    /// <summary>
    /// Environment variables for a spawned runtime. The process gets nothing of the host's environment but <c>PATH</c>,
    /// the proxy variables (<c>HTTPS_PROXY</c>, <c>HTTP_PROXY</c>, <c>NO_PROXY</c>) and a home under
    /// <see cref="BaseDirectory"/>, then these.
    /// </summary>
    public Dictionary<string, string> Environment { get; } = new(StringComparer.Ordinal);

    /// <summary>The host of a runtime reached over TCP.</summary>
    public string? TcpHost { get; set; }

    /// <summary>The port of a runtime reached over TCP.</summary>
    public int? TcpPort { get; set; }

    /// <summary>The token a runtime reached over TCP expects.</summary>
    public string? TcpConnectionToken { get; set; }

    /// <summary>
    /// The wire format of the model endpoint, as the runtime names its provider types: <c>anthropic</c> (the Messages
    /// API) by default, or <c>openai</c>.
    /// </summary>
    public string EndpointType { get; set; } = "anthropic";

    /// <summary>
    /// How often the supervisor checks that the runtime still answers while a turn is open; five seconds by default.
    /// A runtime that does not answer fails the open turns.
    /// </summary>
    public TimeSpan HealthCheckInterval { get; set; } = TimeSpan.FromSeconds(5);
}
