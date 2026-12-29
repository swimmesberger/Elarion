using System.Net.Http.Headers;
using System.Text.Json;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Agents;

/// <summary>A model the endpoint offers, with its limits when the endpoint or the configuration says.</summary>
public sealed record AgentModelInfo {
    /// <summary>The model's name at the endpoint.</summary>
    public required string Name { get; init; }

    /// <summary>A name to show, when the endpoint gives one.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Its limits, or <see langword="null"/> when neither the configuration nor the endpoint says.</summary>
    public AgentModelLimits? Limits { get; init; }

    /// <summary>
    /// Whether the model can call tools, as the endpoint's <c>supports_tools</c> says; <see langword="null"/> when it
    /// does not say. A model that cannot is not offered to agents.
    /// </summary>
    public bool? SupportsTools { get; init; }
}

/// <summary>
/// The models of the model endpoint (ADR-0207 decision 9): read from its <c>GET /v1/models</c> at run time and kept for
/// <see cref="AgentsOptions.ModelListCacheDuration"/>; limits configured for a model win over the endpoint's.
/// </summary>
[UsesCapability(ElarionCapability.Agents)]
public sealed class AgentModelCatalog : IDisposable {
    private readonly AgentsOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<AgentModelCatalog> _logger;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<AgentModelInfo>? _endpointModels;
    private DateTimeOffset _readAt;

    /// <summary>Creates the catalogue.</summary>
    /// <param name="options">The agents' options.</param>
    /// <param name="time">The clock the cache runs on.</param>
    /// <param name="logger">Where a failed read is logged.</param>
    public AgentModelCatalog(AgentsOptions options, TimeProvider time, ILogger<AgentModelCatalog> logger) {
        _options = options;
        _time = time;
        _logger = logger;
        _http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    /// <summary>
    /// Lists the endpoint's models an agent can use, with the configured ones it does not list; a model the endpoint
    /// says cannot call tools is left out, and the endpoint's list is empty when it cannot be read.
    /// </summary>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<IReadOnlyList<AgentModelInfo>> ListAsync(CancellationToken ct) {
        var endpoint = await ReadEndpointAsync(ct).ConfigureAwait(false);
        var models = new List<AgentModelInfo>();
        foreach (var model in endpoint.Where(static model => model.SupportsTools is not false))
            models.Add(_options.Models.TryGetValue(model.Name, out var configured) ? model with { Limits = configured } : model);
        foreach (var (name, limits) in _options.Models)
            if (!endpoint.Any(model => string.Equals(model.Name, name, StringComparison.Ordinal)))
                models.Add(new AgentModelInfo { Name = name, Limits = limits });
        return models;
    }

    /// <summary>
    /// Resolves a model a turn uses: its configured limits, otherwise the endpoint's, otherwise none (the runtime's
    /// defaults).
    /// </summary>
    /// <param name="name">The model's name.</param>
    /// <param name="ct">A cancellation token.</param>
    public async ValueTask<AgentModel> ResolveAsync(string name, CancellationToken ct) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        // The endpoint is read even for a configured model: only it says whether the model can call tools.
        var endpoint = await ReadEndpointAsync(ct).ConfigureAwait(false);
        var listed = endpoint.FirstOrDefault(model => string.Equals(model.Name, name, StringComparison.Ordinal));
        return new AgentModel {
            Name = name, Limits = _options.Models.TryGetValue(name, out var configured) ? configured : listed?.Limits,
            SupportsTools = listed?.SupportsTools
        };
    }

    private async ValueTask<IReadOnlyList<AgentModelInfo>> ReadEndpointAsync(CancellationToken ct) {
        if (_endpointModels is { } cached && _time.GetUtcNow() - _readAt < _options.ModelListCacheDuration)
            return cached;
        if (_options.ModelEndpoint.BaseUrl is not { } baseUrl)
            return [];

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try {
            if (_endpointModels is { } again && _time.GetUtcNow() - _readAt < _options.ModelListCacheDuration)
                return again;

            IReadOnlyList<AgentModelInfo> models;
            try {
                models = await FetchAsync(baseUrl, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException &&
                                       !ct.IsCancellationRequested) {
                _logger.LogWarning(ex, "The model endpoint's model list could not be read");
                models = [];
            }

            _endpointModels = models;
            _readAt = _time.GetUtcNow();
            return models;
        }
        finally {
            _gate.Release();
        }
    }

    private async Task<IReadOnlyList<AgentModelInfo>> FetchAsync(Uri baseUrl, CancellationToken ct) {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUrl, "v1/models"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        if (_options.ModelEndpoint.ApiKey is { } key)
            request.Headers.TryAddWithoutValidation("x-api-key", key);
        foreach (var (name, value) in _options.ModelEndpoint.Headers)
            request.Headers.TryAddWithoutValidation(name, value);

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
        return Parse(document.RootElement);
    }

    // The Models API: { "data": [ { "id", "display_name", … } ] }. An endpoint that publishes limits adds them to an
    // entry under one of the names other endpoints use, any of them read, and may say whether the model calls tools
    // (supports_tools); each is absent when the endpoint does not know. The entry of "auto" carries the limits of
    // whatever model answers it.
    internal static IReadOnlyList<AgentModelInfo> Parse(JsonElement root) {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind is not JsonValueKind.Array)
            return [];

        var models = new List<AgentModelInfo>();
        foreach (var entry in data.EnumerateArray()) {
            if (!entry.TryGetProperty("id", out var id) || id.ValueKind is not JsonValueKind.String)
                continue;

            var context = Int(entry, "context_length") ?? Int(entry, "max_input_tokens");
            var output = Int(entry, "max_output_tokens") ?? Int(entry, "max_tokens");
            models.Add(new AgentModelInfo {
                Name = id.GetString()!,
                DisplayName = entry.TryGetProperty("display_name", out var display) && display.ValueKind is JsonValueKind.String
                    ? display.GetString()
                    : null,
                Limits = context is null && output is null ? null : new AgentModelLimits { ContextTokens = context, MaxOutputTokens = output },
                SupportsTools = entry.TryGetProperty("supports_tools", out var tools) && tools.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? tools.GetBoolean()
                    : null
            });
        }

        return models;
    }

    private static int? Int(JsonElement entry, string name) {
        return entry.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.Number &&
               value.TryGetInt32(out var number)
            ? number
            : null;
    }

    /// <inheritdoc />
    public void Dispose() {
        _http.Dispose();
        _gate.Dispose();
    }
}

/// <summary>The system prompt's base text (ADR-0207 decision 7).</summary>
public static class AgentPrompt {
    /// <summary>
    /// Elarion's neutral base text: the agent acts for the signed-in user, its tools are the application's operations
    /// with that user's rights, errors come back as JSON, and nothing is claimed that a tool did not confirm.
    /// </summary>
    public const string DefaultBaseText =
        "You act for the signed-in user of this application. Your tools are the application's own operations, and " +
        "each runs with that user's rights: you can do only what they may do. A tool answers with JSON. When it fails, " +
        "the answer has an \"error\" member with a code and a message: explain it to the user or correct your call, " +
        "and do not repeat the same call unchanged. Some calls ask the user for approval first; when they decline, " +
        "accept it. Never say that something happened unless a tool's answer confirmed it.";

    /// <summary>Joins the base text and an agent's instructions.</summary>
    /// <param name="baseText">The base text; empty for none.</param>
    /// <param name="instructions">The agent's instructions.</param>
    public static string Compose(string baseText, string instructions) {
        if (string.IsNullOrWhiteSpace(baseText))
            return instructions;
        return string.IsNullOrWhiteSpace(instructions) ? baseText : baseText + "\n\n" + instructions;
    }
}
