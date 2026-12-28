using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Elarion.Abstractions.Idempotency;

namespace Elarion.Schema.Contracts;

/// <summary>
/// Compares two OpenAPI documents of one HTTP API (spec 0161, FR-001, last column): what an outsider sends, what it gets, and
/// how it signs in. The document is written by <c>Microsoft.AspNetCore.OpenApi</c>, so only what that writes is read.
/// </summary>
internal static partial class HttpApiContracts {
    private static readonly HashSet<string> Verbs = ["get", "put", "post", "delete", "options", "head", "patch", "trace"];

    // Words for a person, and names a document gives its shared types (FR-003).
    private static readonly HashSet<string> Words = [
        "openapi", "info", "tags", "components", "paths", "summary", "description", "security", "externalDocs",
        "parameters", "requestBody", "responses",
        // Says the same as the parameter of the key.
        "x-elarion-idempotent"
    ];

    private static readonly string IdempotencyKey = $"header {IdempotencyKeyNames.HttpHeader.ToLowerInvariant()}";

    public static void Compare(JsonObject released, JsonObject current, ContractReport report) {
        var now = Operations(current);
        foreach (var (key, before) in Operations(released))
            if (now.TryGetValue(key, out var after)) new Pair(released, current, before.Name, report).Compare(before, after);
            else report.Add(ContractChangeKind.ContractRemoved, ContractPosition.OutsiderRequest, before.Name);

        CompareRest(released, current, "the document", "", report);
    }

    private static void CompareRest(JsonObject before, JsonObject now, string place, string path, ContractReport report) {
        foreach (var member in before.Select(static entry => entry.Key).Union(now.Select(static entry => entry.Key)))
            if (!Words.Contains(member) && !JsonNode.DeepEquals(before[member], now[member]))
                report.Add(ContractChangeKind.Other, ContractPosition.OutsiderAnswer, place, path, member);
    }

    // The operations by verb and path. What a parameter of the path is called does not matter to a caller.
    private static Dictionary<string, Operation> Operations(JsonObject document) {
        var operations = new Dictionary<string, Operation>(StringComparer.Ordinal);
        foreach (var (path, item) in document["paths"] as JsonObject ?? [])
            foreach (var (verb, node) in item as JsonObject ?? []) {
                if (!Verbs.Contains(verb) || node is not JsonObject operation) continue;

                var name = $"{verb.ToUpperInvariant()} {path}";
                operations.TryAdd(Parameter().Replace(name, "{}"),
                    new Operation(name, path, operation, item!["parameters"] as JsonArray));
            }

        return operations;
    }

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex Parameter();

    private sealed record Operation(string Name, string Path, JsonObject Node, JsonArray? SharedParameters);

    private sealed class Pair(JsonObject released, JsonObject current, string name, ContractReport report) {
        public void Compare(Operation before, Operation now) {
            CompareParameters(Parameters(before, released), Parameters(now, current));
            CompareBody(Resolve(before.Node["requestBody"], released), Resolve(now.Node["requestBody"], current));
            CompareResponses(before.Node["responses"] as JsonObject ?? [], now.Node["responses"] as JsonObject ?? []);
            CompareSecurity(before.Node["security"] ?? released["security"], now.Node["security"] ?? current["security"]);
            CompareRest(before.Node, now.Node, name, "", report);
        }

        // By place and name; a parameter of the path by its position, which is what a caller fills in.
        private static Dictionary<string, JsonObject> Parameters(Operation operation, JsonObject root) {
            var parameters = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var node in (operation.SharedParameters ?? []).Concat(operation.Node["parameters"] as JsonArray ?? [])) {
                if (Resolve(node, root) is not { } parameter) continue;

                var place = SchemaShape.Text(parameter["in"]) ?? "";
                var parameterName = SchemaShape.Text(parameter["name"]) ?? "";
                parameters[place switch {
                    "path" => $"path {operation.Path[..Math.Max(0, operation.Path.IndexOf($"{{{parameterName}}}", StringComparison.Ordinal))].Count(static c => c == '{')}",
                    // Header names have no case.
                    "header" => $"header {parameterName.ToLowerInvariant()}",
                    _ => $"{place} {parameterName}"
                }] = parameter;
            }

            return parameters;
        }

        private void CompareParameters(Dictionary<string, JsonObject> before, Dictionary<string, JsonObject> now) {
            // The key of an idempotent operation is a parameter like no other: it has a way out of its own.
            before.Remove(IdempotencyKey, out var oldKey);
            now.Remove(IdempotencyKey, out var newKey);
            if (newKey is not null && SchemaShape.Is(newKey, "required") && !(oldKey is not null && SchemaShape.Is(oldKey, "required")))
                report.Add(ContractChangeKind.IdempotencyKeyRequired, ContractPosition.OutsiderRequest, name);
            if (oldKey is not null && newKey is null)
                report.Add(ContractChangeKind.IdempotencyRemoved, ContractPosition.OutsiderRequest, name);

            foreach (var (key, parameter) in before) {
                var member = SchemaShape.Text(parameter["name"]) ?? key;
                var place = $"the {SchemaShape.Text(parameter["in"])} of {name}";
                if (!now.TryGetValue(key, out var other)) {
                    report.Add(ContractChangeKind.MemberRemoved, ContractPosition.OutsiderRequest, place, member);
                    continue;
                }

                if (!SchemaShape.Is(parameter, "required") && SchemaShape.Is(other, "required"))
                    report.Add(ContractChangeKind.MemberBecameRequired, ContractPosition.OutsiderRequest, place, member);
                SchemaComparer.Compare(parameter["schema"], other["schema"], ContractPosition.OutsiderRequest, place, report.Add,
                    path: member, releasedRoot: released, currentRoot: current);
                foreach (var keyword in (string[])["style", "explode", "allowReserved", "content"])
                    if (!JsonNode.DeepEquals(parameter[keyword], other[keyword]))
                        report.Add(ContractChangeKind.Other, ContractPosition.OutsiderRequest, place, member, keyword);
            }

            foreach (var (key, parameter) in now)
                if (!before.ContainsKey(key) && SchemaShape.Is(parameter, "required"))
                    report.Add(ContractChangeKind.MemberAddedRequired, ContractPosition.OutsiderRequest,
                        $"the {SchemaShape.Text(parameter["in"])} of {name}", SchemaShape.Text(parameter["name"]) ?? key);
        }

        private void CompareBody(JsonObject? before, JsonObject? now) {
            var place = $"the body of {name}";
            if (before is null) {
                if (now is not null && SchemaShape.Is(now, "required"))
                    report.Add(ContractChangeKind.MemberAddedRequired, ContractPosition.OutsiderRequest, place);
                return;
            }

            if (now is null) {
                report.Add(ContractChangeKind.MemberRemoved, ContractPosition.OutsiderRequest, place);
                return;
            }

            if (!SchemaShape.Is(before, "required") && SchemaShape.Is(now, "required"))
                report.Add(ContractChangeKind.MemberBecameRequired, ContractPosition.OutsiderRequest, place);
            CompareContent(before, now, ContractPosition.OutsiderRequest, place, report.Add);
        }

        private void CompareContent(
            JsonObject before, JsonObject now, ContractPosition position, string place, Action<ContractFinding> add) {
            var old = before["content"] as JsonObject ?? [];
            var types = now["content"] as JsonObject ?? [];
            foreach (var (type, media) in old)
                if (types[type] is { } other)
                    SchemaComparer.Compare(media?["schema"], other["schema"], position, place, add, releasedRoot: released, currentRoot: current);
                else
                    add(new ContractFinding {
                        Kind = ContractChangeKind.TypeChanged, Position = position, Place = place,
                        Detail = $"{type} to {(types.Count == 0 ? "nothing" : string.Join(" or ", types.Select(static entry => entry.Key)))}"
                    });
        }

        private void CompareResponses(JsonObject before, JsonObject now) {
            foreach (var (status, node) in before) {
                if (Resolve(node, released) is not { } response) continue;

                var place = $"the answer {status} of {name}";
                var success = status.StartsWith('2');
                if (Resolve(now[status], current) is not { } other) {
                    // An error that no longer comes hurts nobody.
                    if (success) report.Add(ContractChangeKind.ContractRemoved, ContractPosition.OutsiderAnswer, place);
                    continue;
                }

                CompareContent(response, other, ContractPosition.OutsiderAnswer, place, success ? report.Add : AddError);
                foreach (var (header, _) in response["headers"] as JsonObject ?? [])
                    if (!(other["headers"] as JsonObject ?? []).Any(entry => string.Equals(entry.Key, header, StringComparison.OrdinalIgnoreCase)))
                        report.Add(ContractChangeKind.MemberRemoved, ContractPosition.OutsiderAnswer, $"the headers of {place}", header);
            }

            foreach (var (status, _) in now)
                if (status.StartsWith('2') && !before.ContainsKey(status))
                    report.Add(ContractChangeKind.Other, ContractPosition.OutsiderAnswer, name, "", $"the answer {status}");
        }

        // The codes of a status are a list of values or of cases. A new error code is fine: a caller branches on those it
        // knows and has the status for the others.
        private void AddError(ContractFinding finding) {
            if (finding is not ({ Kind: ContractChangeKind.KindAdded, Path: "" } or { Kind: ContractChangeKind.EnumValueAdded, Path: "code" }))
                report.Add(finding);
        }

        // Each way to sign in that worked has to work still: one of the current ones asks for nothing beyond it.
        private void CompareSecurity(JsonNode? before, JsonNode? now) {
            var ways = Ways(now, current);
            if (ways.Count == 0) return;

            foreach (var way in Ways(before, released) is { Count: > 0 } old ? old : [[]])
                if (!ways.Any(other => other.Keys.All(way.ContainsKey))) {
                    report.Add(ContractChangeKind.AccessStricter, ContractPosition.OutsiderRequest, name,
                        detail: "a sign-in with " + string.Join(" or ", ways.Select(static other => string.Join(" and ", other.Values))));
                    return;
                }
        }

        // What each way asks for: by what a caller sends, which another header or another scheme changes and another name in
        // the document does not, with the words for it. A scope is one more thing asked for.
        private static List<Dictionary<string, string>> Ways(JsonNode? security, JsonObject root) {
            var ways = new List<Dictionary<string, string>>();
            foreach (var entry in (security as JsonArray ?? []).OfType<JsonObject>()) {
                var way = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (scheme, scopes) in entry) {
                    var definition = Resolve(((root["components"] as JsonObject)?["securitySchemes"] as JsonObject)?[scheme], root);
                    var sent = definition is null
                        ? ""
                        : string.Join(' ', ((string[])["type", "scheme", "in", "name", "openIdConnectUrl"])
                            .Select(member => SchemaShape.Text(definition[member])).OfType<string>()).ToLowerInvariant();
                    var key = sent.Length == 0 ? scheme : sent;
                    way[key] = sent.Length == 0 ? $"'{scheme}'" : $"'{scheme}' ({sent})";
                    foreach (var scope in (scopes as JsonArray ?? []).Select(SchemaShape.Text).OfType<string>())
                        way[$"{key} {scope}"] = $"the scope '{scope}'";
                }

                ways.Add(way);
            }

            return ways;
        }

        private static JsonObject? Resolve(JsonNode? node, JsonObject root) {
            return node is JsonObject ? SchemaShape.Follow(node, root) : null;
        }
    }
}
