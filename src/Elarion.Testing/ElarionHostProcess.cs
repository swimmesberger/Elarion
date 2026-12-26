using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Elarion.Testing;

/// <summary>
/// The host as an operator runs it: a process of its own, configured through its environment and called over HTTP. It shows
/// what a test host inside the test's process cannot: that the published Native AOT executable works, and how the server
/// starts, waits, answers for its health and ends.
/// </summary>
/// <remarks>
/// Each server gets a free port of the loopback, so tests may run in parallel. A host that sets its addresses itself, in code
/// or under <c>Kestrel:Endpoints</c>, does not listen there. Disposing ends the process and every process it started.
/// </remarks>
/// <example>
/// <code>
/// await using var host = ElarionHostProcess.Start(new ElarionHostProcessOptions {
///     Executable = Environment.GetEnvironmentVariable("PUBLISHED_HOST") ?? "Orders.Api",
///     Settings = new Dictionary&lt;string, string?&gt; { ["ConnectionStrings:Orders"] = database.ConnectionString }
/// });
/// await host.WaitForHealthAsync(cancellationToken);
/// var (status, order) = await host.Client.CallOperationAsync("orders.place", new { sku = "A-1" }, cancellationToken);
/// </code>
/// </example>
public sealed class ElarionHostProcess : IAsyncDisposable {
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(50);
    private static readonly ConcurrentDictionary<int, byte> UsedPorts = new();

    private readonly ElarionHostProcessOptions _options;
    private readonly HostExecutable _executable;
    private readonly Process _process;
    private readonly ConcurrentQueue<string> _log = new();
    private int _isDisposed;

    private ElarionHostProcess(ElarionHostProcessOptions options, HostExecutable executable, Uri address) {
        _options = options;
        _executable = executable;
        Address = address;
        Client = new HttpClient { BaseAddress = address, Timeout = options.Patience };
        _process = new Process { StartInfo = StartInfo(options, executable, address, options.Arguments) };
    }

    /// <summary>The server's address.</summary>
    public Uri Address { get; }

    /// <summary>Calls the server; <see cref="ElarionOperationHttpClientExtensions"/> calls its operations.</summary>
    public HttpClient Client { get; }

    /// <summary>What the server has written so far, to both outputs.</summary>
    public string Log => string.Join(Environment.NewLine, _log);

    /// <summary>Starts the server and returns at once; <see cref="WaitForHealthAsync(CancellationToken)"/> waits for it.</summary>
    /// <param name="options">The executable and its settings.</param>
    /// <exception cref="FileNotFoundException">There is no such executable.</exception>
    public static ElarionHostProcess Start(ElarionHostProcessOptions options) {
        ArgumentNullException.ThrowIfNull(options);
        var executable = HostExecutable.Prepare(options);
        var host = new ElarionHostProcess(options, executable, FreeAddress());
        try {
            host._process.OutputDataReceived += (_, line) => host.Keep(line.Data);
            host._process.ErrorDataReceived += (_, line) => host.Keep(line.Data);
            host._process.Start();
            host._process.BeginOutputReadLine();
            host._process.BeginErrorReadLine();
            return host;
        }
        catch {
            host.Client.Dispose();
            host._process.Dispose();
            executable.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Runs the executable with <paramref name="arguments"/> until it ends, without a server: a command such as
    /// <c>db status</c>.
    /// </summary>
    /// <param name="options">The executable and its settings; <see cref="ElarionHostProcessOptions.Arguments"/> is not used.</param>
    /// <param name="arguments">The command line.</param>
    /// <param name="cancellationToken">Ends the process.</param>
    /// <exception cref="TimeoutException">The command did not end in time; its process was ended.</exception>
    public static async Task<ElarionHostCommandResult> RunAsync(
        ElarionHostProcessOptions options, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(arguments);
        using var executable = HostExecutable.Prepare(options);
        return await RunAsync(options, executable, FreeAddress(), arguments, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a command of the executable with the settings of this server, its address included: <c>health</c> asks this
    /// server.
    /// </summary>
    /// <param name="arguments">The command line.</param>
    /// <param name="cancellationToken">Ends the command's process.</param>
    /// <exception cref="TimeoutException">The command did not end in time; its process was ended.</exception>
    public Task<ElarionHostCommandResult> RunCommandAsync(
        IReadOnlyList<string> arguments, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(arguments);
        return RunAsync(_options, _executable, Address, arguments, cancellationToken);
    }

    /// <summary>Waits until the server is healthy.</summary>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <exception cref="InvalidOperationException">The server ended; the message holds its log.</exception>
    /// <exception cref="TimeoutException">It did not become healthy in time; the message holds its log.</exception>
    public Task WaitForHealthAsync(CancellationToken cancellationToken = default) {
        return WaitForHealthAsync(HttpStatusCode.OK, cancellationToken);
    }

    /// <summary>Waits until the server answers for its health with <paramref name="expected"/>.</summary>
    /// <param name="expected">The status; <see cref="HttpStatusCode.ServiceUnavailable"/> while it is not healthy.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <exception cref="InvalidOperationException">The server ended; the message holds its log.</exception>
    /// <exception cref="TimeoutException">It did not answer so in time; the message holds its log.</exception>
    public Task WaitForHealthAsync(HttpStatusCode expected, CancellationToken cancellationToken = default) {
        var last = "nothing";
        return WaitUntilAsync(async () => {
            try {
                using var answer = await Client.GetAsync(_options.HealthPath, cancellationToken).ConfigureAwait(false);
                last = $"{(int)answer.StatusCode}";
                return answer.StatusCode == expected;
            }
            catch (HttpRequestException exception) {
                last = exception.Message;
                return false;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
                last = "not there in time";
                return false;
            }
        }, () => $"The health answer was {last}, not {(int)expected}.", cancellationToken);
    }

    /// <summary>Waits until <see cref="Log"/> contains <paramref name="text"/>.</summary>
    /// <param name="text">The text, compared exactly.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <exception cref="InvalidOperationException">The server ended without it; the message holds its log.</exception>
    /// <exception cref="TimeoutException">The text did not come in time; the message holds the log.</exception>
    public Task WaitForLogAsync(string text, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(text);
        return WaitUntilAsync(() => Task.FromResult(Log.Contains(text, StringComparison.Ordinal)),
            () => $"The log does not say '{text}'.", cancellationToken);
    }

    /// <summary>Waits until the server has ended by itself, and returns its exit code.</summary>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <exception cref="TimeoutException">It did not end in time; the message holds its log.</exception>
    public async Task<int> WaitForExitAsync(CancellationToken cancellationToken = default) {
        try {
            await _process.WaitForExitAsync(cancellationToken).WaitAsync(_options.Patience, cancellationToken)
                .ConfigureAwait(false);
            return _process.ExitCode;
        }
        catch (TimeoutException) {
            throw new TimeoutException(WithLog("The server did not end."));
        }
    }

    /// <summary>Ends the server and every process it started.</summary>
    public async ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0) return;

        Client.Dispose();
        await EndAsync(_process).ConfigureAwait(false);
        _process.Dispose();
        _executable.Dispose();
    }

    private static async Task<ElarionHostCommandResult> RunAsync(ElarionHostProcessOptions options,
        HostExecutable executable, Uri address, IReadOnlyList<string> arguments, CancellationToken cancellationToken) {
        using var process = new Process { StartInfo = StartInfo(options, executable, address, arguments) };
        process.Start();
        // Read while it runs: a process whose output nobody takes stops when the pipe is full.
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try {
            await process.WaitForExitAsync(cancellationToken).WaitAsync(options.Patience, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException) {
            await EndAsync(process).ConfigureAwait(false);
            if (exception is OperationCanceledException) throw;

            throw new TimeoutException($"'{string.Join(' ', arguments)}' did not end within {options.Patience}."
                                       + $"{Environment.NewLine}{await output}{await error}");
        }

        return new ElarionHostCommandResult { ExitCode = process.ExitCode, Output = await output, Error = await error };
    }

    private async Task WaitUntilAsync(Func<Task<bool>> isReached, Func<string> describe, CancellationToken cancellationToken) {
        var waited = Stopwatch.StartNew();
        while (true) {
            // Read before the question: what the server wrote or answered before it ended still counts.
            var hasEnded = _process.HasExited;
            if (hasEnded) await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (await isReached().ConfigureAwait(false)) return;
            if (hasEnded) throw new InvalidOperationException(WithLog($"{describe()} The server ended with {_process.ExitCode}."));
            if (waited.Elapsed > _options.Patience) throw new TimeoutException(WithLog(describe()));

            await Task.Delay(Pause, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task EndAsync(Process process) {
        try {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) {
            // It has ended already.
        }

        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static ProcessStartInfo StartInfo(ElarionHostProcessOptions options, HostExecutable executable, Uri address,
        IReadOnlyList<string> arguments) {
        var start = new ProcessStartInfo(executable.Path, arguments) {
            // Where its settings files are, when it has any.
            WorkingDirectory = Path.GetDirectoryName(executable.Path),
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment["ASPNETCORE_ENVIRONMENT"] = options.EnvironmentName;
        start.Environment["DOTNET_ENVIRONMENT"] = options.EnvironmentName;
        start.Environment["ASPNETCORE_URLS"] = address.GetLeftPart(UriPartial.Authority);
        foreach (var (key, value) in options.Settings) {
            var name = key.Replace(":", "__", StringComparison.Ordinal);
            if (value is null) start.Environment.Remove(name);
            else start.Environment[name] = value;
        }

        return start;
    }

    // The port is free when it is taken, and the server binds it a moment later. No port is given twice in one test run.
    private static Uri FreeAddress() {
        while (true) {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            if (UsedPorts.TryAdd(port, 0)) return new Uri($"http://127.0.0.1:{port}");
        }
    }

    private string WithLog(string message) {
        return $"{message}{Environment.NewLine}{Log}";
    }

    private void Keep(string? line) {
        if (line is not null) _log.Enqueue(line);
    }

    /// <summary>The executable to start, in its folder or alone in one of its own.</summary>
    private sealed class HostExecutable : IDisposable {
        private readonly string? _folder;

        private HostExecutable(string path, string? folder) {
            Path = path;
            _folder = folder;
        }

        public string Path { get; }

        public static HostExecutable Prepare(ElarionHostProcessOptions options) {
            ArgumentException.ThrowIfNullOrWhiteSpace(options.Executable);
            var path = System.IO.Path.GetFullPath(options.Executable, AppContext.BaseDirectory);
            if (OperatingSystem.IsWindows() && !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) path += ".exe";
            if (!File.Exists(path))
                throw new FileNotFoundException(
                    $"There is no host executable at '{path}'. Reference the host's project from the test project, so that the "
                    + "build copies its executable here, or give the path of a published one.", path);

            if (!options.RunAlone) return new HostExecutable(path, null);

            var folder = Directory.CreateTempSubdirectory("elarion-host-").FullName;
            var alone = System.IO.Path.Combine(folder, System.IO.Path.GetFileName(path));
            File.Copy(path, alone);
            return new HostExecutable(alone, folder);
        }

        public void Dispose() {
            if (_folder is not null) Directory.Delete(_folder, recursive: true);
        }
    }
}
