using System.Net;
using Elarion.Abstractions.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Elarion.AspNetCore;

/// <summary>
/// The command <c>health</c> (ADR-0272): asks the server that runs with the same settings for its health and ends with 0 when
/// it is healthy, 1 when it is not or does not answer, 2 for an address it cannot use. For a container's health check in an
/// image that has neither a shell nor <c>curl</c>.
/// </summary>
internal sealed class HealthCommand : IElarionCommand {
    /// <summary>Where the health is mapped. Fixed, because the command runs before the host maps anything.</summary>
    public const string Path = "/healthz";

    public static readonly HealthCommand Instance = new();

    private const string AddressOption = "--address";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private HealthCommand() {
    }

    public IReadOnlyList<string> Groups { get; } = ["health"];

    public async Task<int> RunAsync(ElarionCommandContext context, CancellationToken cancellationToken) {
        if (!TryFindAddress(context, out var address, out var problem)) {
            await context.Error.WriteLineAsync(problem).ConfigureAwait(false);
            return 2;
        }

        using var client = new HttpClient(new SocketsHttpHandler {
            // The server is this machine's: a proxy for the way out does not reach it, and its certificate names the public
            // host. Nothing secret is sent, and the answer is a word.
            UseProxy = false,
            AllowAutoRedirect = false,
            SslOptions = { RemoteCertificateValidationCallback = static (_, _, _, _) => true }
        });
        client.Timeout = Patience;
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Host = AcceptedHost(context.Configuration["AllowedHosts"], address);
        try {
            using var answer = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (answer.StatusCode is HttpStatusCode.OK or HttpStatusCode.ServiceUnavailable) {
                var isHealthy = answer.StatusCode == HttpStatusCode.OK;
                await context.Output.WriteLineAsync(isHealthy ? "Healthy" : "Unhealthy").ConfigureAwait(false);
                return isHealthy ? 0 : 1;
            }

            await context.Error.WriteLineAsync($"{address} answers {(int)answer.StatusCode}"
                                               + (answer.Headers.Location is { } location ? $" to {location}" : "")
                                               + ", which is no health answer: call app.MapElarionHealth(), or name its "
                                               + $"address with {AddressOption}.").ConfigureAwait(false);
            return 1;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException
                                          && !cancellationToken.IsCancellationRequested) {
            await context.Error.WriteLineAsync($"No answer from {address}: {exception.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    private static bool TryFindAddress(ElarionCommandContext context, out Uri address, out string problem) {
        problem = "";
        for (var i = 1; i < context.Arguments.Count; i++) {
            var argument = context.Arguments[i];
            string? value;
            if (argument == AddressOption) value = i + 1 < context.Arguments.Count ? context.Arguments[i + 1] : null;
            else if (argument.StartsWith(AddressOption + "=", StringComparison.Ordinal))
                value = argument[(AddressOption.Length + 1)..];
            else continue;

            if (Uri.TryCreate(value, UriKind.Absolute, out address!) && address.Scheme is "http" or "https") return true;

            problem = $"{AddressOption} needs the whole address of the health, for example "
                      + $"{AddressOption} http://127.0.0.1:8080{Path}.";
            return false;
        }

        if (ServerAddress(context.Configuration) is { } server) {
            address = new Uri(server, Path);
            return true;
        }

        address = null!;
        problem = "The settings name no address and port this command can ask: name the whole address of the health with "
                  + $"{AddressOption}.";
        return false;
    }

    /// <summary>
    /// The address the server listens on, in the order ASP.NET Core decides it, over HTTP when it has both.
    /// <see langword="null"/> when it listens on a socket file or on a port of the system's choice only.
    /// </summary>
    internal static Uri? ServerAddress(IConfiguration configuration) {
        var endpoints = configuration.GetSection("Kestrel:Endpoints").GetChildren()
            .Select(static endpoint => endpoint["Url"]).OfType<string>().ToList();
        if (endpoints.Count > 0) return Choose(endpoints);

        if (configuration["urls"] is { Length: > 0 } urls) return Choose(Split(urls));

        var ports = Split(configuration["http_ports"]).Select(static port => $"http://*:{port}")
            .Concat(Split(configuration["https_ports"]).Select(static port => $"https://*:{port}")).ToList();
        return Choose(ports.Count > 0 ? ports : ["http://localhost:5000"]);
    }

    private static Uri? Choose(IEnumerable<string> urls) {
        return urls.Select(Reachable).OfType<Uri>().OrderBy(static uri => uri.Scheme == "http" ? 0 : 1).FirstOrDefault();
    }

    private static Uri? Reachable(string url) {
        BindingAddress binding;
        try {
            binding = BindingAddress.Parse(url);
        }
        catch (FormatException) {
            return null; // the server refuses it too, and says so
        }

        if (binding.IsUnixPipe || binding.IsNamedPipe || binding.Port == 0) return null;

        // The server listens on every interface for any name that is no address, the loopback included.
        var host = IPAddress.TryParse(binding.Host, out var ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any)
            ? binding.Host
            : binding.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? "localhost" : "127.0.0.1";
        return new UriBuilder(binding.Scheme, host, binding.Port).Uri;
    }

    /// <summary>
    /// The host name to ask with, when the server filters names and the address is none of them;
    /// <see langword="null"/> to ask with the address.
    /// </summary>
    internal static string? AcceptedHost(string? allowedHosts, Uri address) {
        var allowed = Split(allowedHosts);
        if (allowed.Length == 0 || allowed.Any(name => name is "*" or "[::]" or "0.0.0.0"
                                                       || name.Equals(address.Host, StringComparison.OrdinalIgnoreCase)))
            return null;

        return allowed[0].StartsWith("*.", StringComparison.Ordinal) ? "health" + allowed[0][1..] : allowed[0];
    }

    private static string[] Split(string? list) {
        return list?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
    }
}
