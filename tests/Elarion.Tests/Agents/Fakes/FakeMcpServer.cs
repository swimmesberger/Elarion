using System.Collections.Concurrent;
using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Elarion.Tests.Agents.Fakes;

/// <summary>One request the runtime sent to the fake remote MCP server.</summary>
public sealed record LoggedMcpRequest(string HttpMethod, string? RpcMethod, IReadOnlyDictionary<string, string> Headers);

/// <summary>
/// A minimal remote MCP server over Streamable HTTP (JSON responses, no server-sent stream): <c>initialize</c> or
/// <c>server/discover</c> (see <see cref="Discovery"/>),
/// <c>tools/list</c> with a <c>web_search</c> and a <c>fetch_page</c> tool, and <c>tools/call</c>. It stands in for the remote MCP server an
/// application configures for extra tools, and logs the headers of every request so a test sees per-session headers
/// arrive. Ported from the agent-harness spike.
/// </summary>
public sealed class FakeMcpServer {
    /// <summary>The revision that opens a connection with <c>server/discover</c> and no <c>initialize</c>.</summary>
    public const string DiscoveryRevision = "2026-07-28";

    private readonly ConcurrentQueue<LoggedMcpRequest> _requests = new();

    /// <summary>
    /// Whether the server speaks the discovery revision: it answers <c>server/discover</c> and refuses
    /// <c>initialize</c>. Otherwise it speaks the handshake revisions, refusing <c>server/discover</c>, so a client
    /// falls back to <c>initialize</c>. Each refusal makes the other path the only one that works.
    /// </summary>
    public bool Discovery { get; set; }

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

            if (method == (Discovery ? "initialize" : "server/discover"))
                return Results.Text(new JsonObject {
                    ["jsonrpc"] = "2.0", ["id"] = message["id"]!.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" }
                }.ToJsonString(), "application/json");

            JsonNode result = method switch {
                "server/discover" => new JsonObject {
                    ["supportedVersions"] = new JsonArray { (JsonNode)DiscoveryRevision },
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "fake-remote", ["version"] = "1.0" }
                },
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
                            // Declares itself read-only, which a read-only agent session goes by (ADR-0212).
                            ["annotations"] = new JsonObject { ["readOnlyHint"] = true },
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
