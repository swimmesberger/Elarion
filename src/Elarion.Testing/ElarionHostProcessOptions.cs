namespace Elarion.Testing;

/// <summary>Which executable <see cref="ElarionHostProcess"/> starts, and with which settings.</summary>
public sealed record ElarionHostProcessOptions {
    /// <summary>
    /// The host's executable. A relative path is taken from the test's output folder, where the build copies the executable
    /// of a referenced host project, so its assembly name is enough; <c>.exe</c> is added on Windows. Give the absolute path
    /// of a published executable to test that one.
    /// </summary>
    public required string Executable { get; init; }

    /// <summary>
    /// Whether the executable is copied alone into an empty folder and started there, to prove that a published Native AOT
    /// executable needs no file beside it.
    /// </summary>
    public bool RunAlone { get; init; }

    /// <summary>
    /// The settings by their configuration key (<c>ConnectionStrings:Database</c>), passed through the environment.
    /// <see langword="null"/> takes away a setting the test run itself has in its environment, so that a developer's own does
    /// not reach the test.
    /// </summary>
    public IReadOnlyDictionary<string, string?> Settings { get; init; } = new Dictionary<string, string?>();

    /// <summary>Arguments the server is started with.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>The environment's name; <c>Production</c>, as an operator runs it.</summary>
    public string EnvironmentName { get; init; } = "Production";

    /// <summary>Where the host answers for its health; <c>MapElarionHealth()</c> maps <c>/healthz</c>.</summary>
    public string HealthPath { get; init; } = "/healthz";

    /// <summary>How long each wait and each request lasts at most; 30 seconds.</summary>
    public TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>How a command of the host's executable ended.</summary>
public sealed record ElarionHostCommandResult {
    /// <summary>The exit code.</summary>
    public required int ExitCode { get; init; }

    /// <summary>What it wrote to standard output.</summary>
    public required string Output { get; init; }

    /// <summary>What it wrote to standard error.</summary>
    public required string Error { get; init; }
}
