using System.Collections.Concurrent;
using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Elarion.Tests.Agents.Fakes;

/// <summary>One request the runtime sent to the fake remote MCP server.</summary>
public sealed record LoggedMcpRequest(string HttpMethod, string? RpcMethod, IReadOnlyDictionary<string, string> Headers);

/// <summary>
/// A minimal remote MCP server over Streamable HTTP (JSON responses, no server-sent stream): <c>initialize</c>,
/// <c>tools/list</c> with a <c>web_search</c> and a <c>fetch_page</c> tool, and <c>tools/call</c>. It stands in for the remote MCP server an
/// application configures for extra tools, and logs the headers of every request so a test sees per-session headers
/// arrive. Ported from the agent-harness spike.
/// </summary>
public sealed class FakeMcpServer {
    private readonly ConcurrentQueue<LoggedMcpRequest> _requests = new();

    public IReadOnlyList<LoggedMcpRequest> Requests => [.. _requests];

    public void Map(WebApplication app, string path) {
        app.MapMethods(path, ["GET", "DELETE"], (HttpContext context) => {
            Log(context, null);
            return Results.StatusCode(context.Request.Method == "GET" ? 405 : 200);
        });

        app.MapPost(path, async (HttpContext context) => {
            using var reader = new StreamReader(context.Request.Body);
            var text = await reader.ReadToEndAsync(context.RequestAborted);
            JsonObject message;
            try {
                message = JsonNode.Parse(text) as JsonObject ?? [];
            }
            catch (System.Text.Json.JsonException) {
                Log(context, $"(unparsable body: {text.Length} chars, content-type {context.Request.ContentType})");
                return Results.StatusCode(400);
            }

            var method = message["method"]?.GetValue<string>();
            Log(context, method);
            if (message["id"] is null)
                return Results.StatusCode(202);

            JsonNode result = method switch {
                "initialize" => new JsonObject {
                    ["protocolVersion"] = message["params"]?["protocolVersion"]?.GetValue<string>() ?? "2025-06-18",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "fake-remote", ["version"] = "1.0" }
                },
                "tools/list" => new JsonObject {
                    ["tools"] = new JsonArray {
                        new JsonObject {
                            ["name"] = "web_search",
                            ["description"] = "Searches the web.",
                            ["inputSchema"] = new JsonObject {
                                ["type"] = "object",
                                ["properties"] = new JsonObject {
                                    ["query"] = new JsonObject { ["type"] = "string" }
                                },
                                ["required"] = new JsonArray { (JsonNode)"query" }
                            }
                        },
                        new JsonObject {
                            ["name"] = "fetch_page",
                            ["description"] = "Fetches a page.",
                            ["inputSchema"] = new JsonObject {
                                ["type"] = "object",
                                ["properties"] = new JsonObject { ["url"] = new JsonObject { ["type"] = "string" } }
                            }
                        }
                    }
                },
                "tools/call" => new JsonObject {
                    ["content"] = new JsonArray {
                        new JsonObject {
                            ["type"] = "text",
                            ["text"] = $"results for {message["params"]?["arguments"]?["query"]?.GetValue<string>()}"
                        }
                    }
                },
                _ => new JsonObject()
            };
            var response = new JsonObject {
                ["jsonrpc"] = "2.0", ["id"] = message["id"]!.DeepClone(), ["result"] = result
            };
            return Results.Text(response.ToJsonString(), "application/json");
        });
    }

    private void Log(HttpContext context, string? rpcMethod) {
        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, values) in context.Request.Headers)
            headers[name.ToLowerInvariant()] = values.ToString();
        _requests.Enqueue(new LoggedMcpRequest(context.Request.Method, rpcMethod, headers));
    }
}
