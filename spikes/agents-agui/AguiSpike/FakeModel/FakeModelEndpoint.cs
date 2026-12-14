using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AguiSpike.FakeModel;

/// <summary>One request the runtime sent to the fake model endpoint, as logged.</summary>
public sealed record LoggedRequest(
    int Sequence,
    DateTimeOffset At,
    string Method,
    string Path,
    IReadOnlyDictionary<string, string> Headers,
    string? Model,
    bool? Stream,
    IReadOnlyList<string> ToolNames,
    int SystemLength,
    int MessageCount,
    string Reply,
    JsonObject? Body) {
    public string Header(string name) =>
        Headers.TryGetValue(name.ToLowerInvariant(), out var value) ? value : "";
}

/// <summary>
/// A scripted stand-in for a model endpoint, ported from the agent-harness spike: just enough of the Messages API
/// (<c>POST /v1/messages</c> with SSE streaming, <c>POST /v1/messages/count_tokens</c>, <c>GET /v1/models</c>) to script a
/// turn. It logs every request (method, path, headers with the key redacted, model, tool names, size of the system
/// text) and answers from the conversation it is sent:
/// <list type="bullet">
/// <item>the last message carries a <c>tool_result</c>: a text answer that quotes what the model was given;</item>
/// <item>the last user text says <c>call &lt;tool&gt; &lt;json&gt;</c>: a <c>tool_use</c> of that tool with that input;</item>
/// <item>it says <c>slow &lt;n&gt;</c>: <c>n</c> text chunks, 250 ms apart;</item>
/// <item>it says <c>history?</c>: how many messages the request carried;</item>
/// <item>it says <c>both &lt;tool&gt; &lt;json&gt; &amp;&amp; &lt;tool&gt; &lt;json&gt;</c>: two <c>tool_use</c> blocks in one message;</item>
/// <item>anything else: a short text answer.</item>
/// </list>
/// </summary>
public sealed partial class FakeModelEndpoint {
    private static readonly string[] RedactedHeaders = ["x-api-key", "authorization", "proxy-authorization"];

    private readonly ConcurrentQueue<LoggedRequest> _requests = new();
    private int _sequence;
    private int _toolUseIds;

    public IReadOnlyList<LoggedRequest> Requests => [.. _requests];

    /// <summary>Requests the client abandoned before the answer was complete (the stream's consumer went away).</summary>
    public ConcurrentQueue<int> Aborted { get; } = new();

    public void Map(WebApplication app) {
        app.MapGet("/v1/models", (HttpContext context) => {
            Log(context, null, "models list");
            var models = new JsonArray {
                Model("auto", "Auto (the endpoint decides)", 200_000, 8192, true),
                Model("fast", "Fast"),
                Model("text-only", "Text only", 32_000, 2048, false)
            };
            return Results.Text(new JsonObject {
                ["data"] = models, ["has_more"] = false, ["first_id"] = "auto", ["last_id"] = "text-only"
            }.ToJsonString(), "application/json");
        });

        app.MapGet("/v1/models/{id}", (HttpContext context, string id) => {
            Log(context, null, $"model {id}");
            return Results.Text(Model(id, id).ToJsonString(), "application/json");
        });

        app.MapPost("/v1/messages/count_tokens", async (HttpContext context) => {
            var body = await ReadBodyAsync(context);
            var tokens = Math.Max(1, body.ToJsonString().Length / 4);
            Log(context, body, $"count_tokens {tokens}");
            return Results.Text(new JsonObject { ["input_tokens"] = tokens }.ToJsonString(), "application/json");
        });

        app.MapPost("/v1/messages", async (HttpContext context) => {
            var body = await ReadBodyAsync(context);
            var reply = Script(body);
            var sequence = Log(context, body, reply.Describe());
            if (body["stream"]?.GetValue<bool>() == true)
                await StreamAsync(context, body, reply, sequence);
            else
                await WriteMessageAsync(context, body, reply);
        });

        // Anything else the runtime asks for is logged and refused, so an unexpected route shows up in the log.
        app.MapFallback(async (HttpContext context) => {
            var body = context.Request.ContentLength > 0 ? await ReadBodyAsync(context) : null;
            Log(context, body, "404");
            context.Response.StatusCode = 404;
        });
    }

    private static JsonNode Model(string id, string name, int? context = null, int? output = null, bool? tools = null) {
        var model = new JsonObject {
            ["type"] = "model", ["id"] = id, ["display_name"] = name, ["created_at"] = "2026-12-01T00:00:00Z"
        };
        if (context is { } contextLength)
            model["context_length"] = contextLength;
        if (output is { } maxOutput)
            model["max_output_tokens"] = maxOutput;
        if (tools is { } supportsTools)
            model["supports_tools"] = supportsTools;
        return model;
    }

    private static async Task<JsonObject> ReadBodyAsync(HttpContext context) {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(context.RequestAborted);
        return JsonNode.Parse(text) as JsonObject ?? [];
    }

    private int Log(HttpContext context, JsonObject? body, string reply) {
        var sequence = Interlocked.Increment(ref _sequence);
        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, values) in context.Request.Headers) {
            var key = name.ToLowerInvariant();
            var value = values.ToString();
            headers[key] = RedactedHeaders.Contains(key) ? Redact(value) : value;
        }

        var tools = body?["tools"] is JsonArray toolArray
            ? toolArray.Select(static tool => tool?["name"]?.GetValue<string>() ?? "?").ToList()
            : [];
        _requests.Enqueue(new LoggedRequest(sequence, DateTimeOffset.UtcNow, context.Request.Method,
            context.Request.Path + context.Request.QueryString, headers, body?["model"]?.GetValue<string>(),
            body?["stream"]?.GetValue<bool>(), tools, SystemLength(body?["system"]),
            body?["messages"] is JsonArray messages ? messages.Count : 0, reply, (JsonObject?)body?.DeepClone()));
        return sequence;
    }

    private static string Redact(string value) {
        // Keep the scheme ("Bearer") so the log shows which header form the runtime chose.
        var space = value.IndexOf(' ');
        var scheme = space > 0 ? value[..(space + 1)] : "";
        return $"{scheme}<redacted, {value.Length - scheme.Length} chars>";
    }

    private static int SystemLength(JsonNode? system) => system switch {
        null => 0,
        JsonValue value => value.GetValue<string>().Length,
        JsonArray blocks => blocks.Sum(static block => block?["text"]?.GetValue<string>().Length ?? 0),
        _ => system.ToJsonString().Length
    };

    // --- the script ---

    private abstract record Reply {
        public abstract string Describe();
    }

    private sealed record TextReply(string Text, int Chunks = 1, int DelayMs = 0) : Reply {
        public override string Describe() => Chunks > 1 ? $"text in {Chunks} chunks" : $"text: {Truncate(Text, 1200)}";
    }

    private sealed record ToolUseReply(IReadOnlyList<(string Tool, JsonObject Input)> Calls) : Reply {
        public ToolUseReply(string tool, JsonObject input) : this([(tool, input)]) {
        }

        public override string Describe() =>
            string.Join(" ", Calls.Select(static call => $"tool_use {call.Tool} {call.Input.ToJsonString()}"));
    }

    private Reply Script(JsonObject body) {
        if (body["messages"] is not JsonArray { Count: > 0 } messages)
            return new TextReply("(no messages)");
        var last = messages[^1]!;
        if (last["content"] is JsonArray blocks) {
            var results = blocks.Where(static block => block?["type"]?.GetValue<string>() == "tool_result").ToList();
            if (results.Count > 0) {
                var seen = string.Join(" | ", results.Select(static result =>
                    $"is_error={result!["is_error"]?.ToJsonString() ?? "absent"} content={ResultText(result["content"])}"));
                return new TextReply($"The tool answered. Model saw: {seen}");
            }
        }

        var text = UserText(last);
        if (BothDirective().Match(text) is { Success: true } both) {
            var offered = (body["tools"] as JsonArray ?? []).Select(static t => t?["name"]?.GetValue<string>()).ToHashSet();
            var calls = new List<(string, JsonObject)>();
            foreach (var part in both.Groups["calls"].Value.Split(" && ")) {
                var pieces = part.Trim().Split(' ', 2);
                if (!offered.Contains(pieces[0]))
                    return new TextReply($"I was not offered a tool named {pieces[0]}.");
                calls.Add((pieces[0], JsonNode.Parse(pieces.Length > 1 ? pieces[1] : "{}") as JsonObject ?? []));
            }

            return new ToolUseReply(calls);
        }

        if (CallDirective().Match(text) is { Success: true } call) {
            var tools = body["tools"] as JsonArray ?? [];
            var tool = call.Groups["tool"].Value;
            if (tools.All(candidate => candidate?["name"]?.GetValue<string>() != tool))
                return new TextReply($"I was not offered a tool named {tool}.");
            var input = JsonNode.Parse(call.Groups["input"].Value) as JsonObject ?? [];
            return new ToolUseReply(tool, input);
        }

        if (SlowDirective().Match(text) is { Success: true } slow)
            return new TextReply("chunk ", int.Parse(slow.Groups["n"].Value), 250);

        if (text.Contains("history?", StringComparison.Ordinal))
            return new TextReply($"I was sent {messages.Count} messages.");

        return new TextReply("Plain answer from the fake model.");
    }

    private static string ResultText(JsonNode? content) => content switch {
        null => "(none)",
        JsonValue value => value.GetValue<string>(),
        JsonArray parts => string.Join("", parts.Select(static part => part?["text"]?.GetValue<string>() ?? part?.ToJsonString())),
        _ => content.ToJsonString()
    };

    private static string UserText(JsonNode message) => message["content"] switch {
        JsonValue value => value.GetValue<string>(),
        JsonArray parts => string.Join("\n", parts.Where(static part => part?["type"]?.GetValue<string>() == "text")
            .Select(static part => part!["text"]!.GetValue<string>())),
        _ => ""
    };

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length] + "…";

    [GeneratedRegex(@"call (?<tool>[A-Za-z0-9_\-]+) (?<input>\{[^\n]*\})")]
    private static partial Regex CallDirective();

    // The runtime may wrap the user's text, so a directive is found anywhere in it, on a line of its own.
    [GeneratedRegex(@"(?m)^both (?<calls>[^\n]+)$")]
    private static partial Regex BothDirective();

    [GeneratedRegex(@"slow (?<n>\d+)")]
    private static partial Regex SlowDirective();

    // --- the wire ---

    private async Task StreamAsync(HttpContext context, JsonObject body, Reply reply, int sequence) {
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        var model = body["model"]?.GetValue<string>() ?? "auto";
        var ct = context.RequestAborted;
        try {
            await SendAsync(context, "message_start", new JsonObject {
                ["type"] = "message_start",
                ["message"] = new JsonObject {
                    ["id"] = $"msg_{sequence:D3}", ["type"] = "message", ["role"] = "assistant", ["model"] = model,
                    ["content"] = new JsonArray(), ["stop_reason"] = null, ["stop_sequence"] = null,
                    ["usage"] = new JsonObject { ["input_tokens"] = 1000 + sequence, ["output_tokens"] = 1 }
                }
            }, ct);

            string stopReason;
            switch (reply) {
                case ToolUseReply toolUse: {
                    for (var index = 0; index < toolUse.Calls.Count; index++) {
                        var (tool, input) = toolUse.Calls[index];
                        await SendAsync(context, "content_block_start", new JsonObject {
                            ["type"] = "content_block_start", ["index"] = index,
                            ["content_block"] = new JsonObject {
                                ["type"] = "tool_use", ["id"] = NextToolUseId(), ["name"] = tool, ["input"] = new JsonObject()
                            }
                        }, ct);
                        await SendAsync(context, "content_block_delta", new JsonObject {
                            ["type"] = "content_block_delta", ["index"] = index,
                            ["delta"] = new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = input.ToJsonString() }
                        }, ct);
                        await SendAsync(context, "content_block_stop", new JsonObject {
                            ["type"] = "content_block_stop", ["index"] = index
                        }, ct);
                    }

                    stopReason = "tool_use";
                    break;
                }
                case TextReply text: {
                    await SendAsync(context, "content_block_start", new JsonObject {
                        ["type"] = "content_block_start", ["index"] = 0,
                        ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" }
                    }, ct);
                    for (var chunk = 0; chunk < text.Chunks; chunk++) {
                        if (text.DelayMs > 0) await Task.Delay(text.DelayMs, ct);
                        await SendAsync(context, "content_block_delta", new JsonObject {
                            ["type"] = "content_block_delta", ["index"] = 0,
                            ["delta"] = new JsonObject {
                                ["type"] = "text_delta", ["text"] = text.Chunks > 1 ? $"{text.Text}{chunk} " : text.Text
                            }
                        }, ct);
                    }

                    await SendAsync(context, "content_block_stop", new JsonObject {
                        ["type"] = "content_block_stop", ["index"] = 0
                    }, ct);
                    stopReason = "end_turn";
                    break;
                }
                default:
                    throw new InvalidOperationException("Unknown reply.");
            }

            await SendAsync(context, "message_delta", new JsonObject {
                ["type"] = "message_delta",
                ["delta"] = new JsonObject { ["stop_reason"] = stopReason, ["stop_sequence"] = null },
                ["usage"] = new JsonObject { ["output_tokens"] = 42 }
            }, ct);
            await SendAsync(context, "message_stop", new JsonObject { ["type"] = "message_stop" }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            Aborted.Enqueue(sequence);
        }
        catch (IOException) {
            Aborted.Enqueue(sequence);
        }
    }

    /// <summary>
    /// When set, the tool-use ids are long, as an endpoint makes them when it packs state of its own into an id: several
    /// hundred characters of <c>[A-Za-z0-9_-]</c>.
    /// </summary>
    public bool LongToolUseIds { get; set; }

    private string NextToolUseId() {
        var id = $"toolu_{Interlocked.Increment(ref _toolUseIds):D3}";
        return LongToolUseIds ? id + "_" + string.Concat(Enumerable.Repeat("Zm9vYmFy-c3RhdGU_", 30)) : id;
    }

    private static async Task SendAsync(HttpContext context, string eventName, JsonObject data, CancellationToken ct) {
        await context.Response.WriteAsync($"event: {eventName}\ndata: {data.ToJsonString()}\n\n", ct);
        await context.Response.Body.FlushAsync(ct);
    }

    private async Task WriteMessageAsync(HttpContext context, JsonObject body, Reply reply) {
        var content = reply switch {
            ToolUseReply toolUse => new JsonArray([
                .. toolUse.Calls.Select(call => (JsonNode)new JsonObject {
                    ["type"] = "tool_use", ["id"] = NextToolUseId(), ["name"] = call.Tool, ["input"] = call.Input.DeepClone()
                })
            ]),
            TextReply text => new JsonArray { (JsonNode)new JsonObject { ["type"] = "text", ["text"] = text.Text } },
            _ => throw new InvalidOperationException("Unknown reply.")
        };
        var message = new JsonObject {
            ["id"] = "msg_plain", ["type"] = "message", ["role"] = "assistant",
            ["model"] = body["model"]?.GetValue<string>() ?? "auto", ["content"] = content,
            ["stop_reason"] = reply is ToolUseReply ? "tool_use" : "end_turn", ["stop_sequence"] = null,
            ["usage"] = new JsonObject { ["input_tokens"] = 1000, ["output_tokens"] = 42 }
        };
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(message.ToJsonString(), context.RequestAborted);
    }
}
