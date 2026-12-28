using System.Globalization;
using System.Text.Json.Nodes;

namespace Elarion.Schema.Contracts;

/// <summary>The contracts of the operation schema, <c>rpc-schema.json</c>, and how each is compared.</summary>
internal static class OperationContracts {
    /// <summary>The name under which the prefix of the operations is accepted.</summary>
    public const string Prefix = "prefix";

    /// <summary>The name under which everything else of the schema is accepted: permissions, roles, features, constants.</summary>
    public const string Vocabulary = "vocabulary";

    private const string DefaultPrefix = "/rpc";
    private const string Request = "the request";
    private const string Answer = "the answer";

    public static IReadOnlyList<ContractBlock> Blocks { get; } = [
        new() { Kind = "Operation", Path = ["methods"], Position = ContractPosition.Params, Compare = CompareOperation },
        new() { Kind = "HTTP endpoint", Path = ["endpoints"], Position = ContractPosition.Params, Compare = CompareEndpoint },
        new() { Kind = "Client event", Path = ["events"], Position = ContractPosition.Answer, Compare = CompareTopic },
        new() {
            Kind = "Session section", Path = ["capabilities", "sections"], Position = ContractPosition.Answer,
            Compare = static (before, now, report) =>
                SchemaComparer.Compare(before, now, ContractPosition.Answer, "the section", report.Add)
        }
    ];

    // Members of the document that are no promise: what the format is called, and where a module comes from.
    private static readonly HashSet<string> NoPromise = ["$schema", "title", "packages"];

    public static bool IsNoPromise(string member) {
        return NoPromise.Contains(member);
    }

    /// <summary>The contract a member of the document outside the blocks belongs to.</summary>
    public static ContractIdentity RestOf(string member) {
        return member == Prefix ? new ContractIdentity("Address", Prefix) : new ContractIdentity("Vocabulary", Vocabulary);
    }

    /// <summary>Compares the prefix and the vocabulary, which are one contract each.</summary>
    public static void CompareRest(JsonObject released, JsonObject current, List<ContractChange> changes) {
        var before = SchemaShape.Text(released[Prefix]) ?? DefaultPrefix;
        var now = SchemaShape.Text(current[Prefix]) ?? DefaultPrefix;
        if (before != now)
            new ContractReport(RestOf(Prefix), changes).Add(ContractChangeKind.AddressChanged, ContractPosition.Params,
                "the prefix of the operations", detail: $"'{before}' to '{now}'");

        var report = new ContractReport(RestOf(Vocabulary), changes);
        foreach (var member in released.Select(static entry => entry.Key).Union(current.Select(static entry => entry.Key))) {
            if (member == Prefix || NoPromise.Contains(member) || Blocks.Any(block => block.Path is [var name] && name == member)) continue;

            CompareData(released[member], current[member], member, report);
        }
    }

    // Values, not schemas. What is new is said by nobody; what is gone or different is a note with its path.
    private static void CompareData(JsonNode? before, JsonNode? now, string path, ContractReport report) {
        // The sections are contracts of their own, so the object around them is looked into, whether it is there or not.
        if (path == "capabilities") now ??= new JsonObject();
        if (before is null || JsonNode.DeepEquals(before, now) || path == "capabilities.sections") return;

        switch (before, now) {
            case (_, null):
                Gone(path);
                break;
            case (JsonObject old, JsonObject current):
                foreach (var (name, value) in old)
                    // Words for a person (FR-003).
                    if (name is not ("label" or "description")) CompareData(value, current[name], $"{path}.{name}", report);
                break;
            case (JsonArray old, JsonArray current):
                foreach (var entry in old) {
                    var key = Key(entry);
                    var match = current.FirstOrDefault(other => Key(other) == key);
                    if (match is null) Gone($"{path}.{key}");
                    else if (entry is JsonObject) CompareData(entry, match, $"{path}.{key}", report);
                }

                break;
            default:
                report.Add(ContractChangeKind.Other, ContractPosition.Answer, "the vocabulary", path);
                break;
        }

        void Gone(string gone) {
            report.Add(ContractChangeKind.OptionalMemberRemoved, ContractPosition.Answer, "the vocabulary", gone);
        }

        static string Key(JsonNode? entry) {
            return entry is JsonObject named
                ? SchemaShape.Text(named["permission"]) ?? SchemaShape.Text(named["id"]) ?? named.ToJsonString()
                : SchemaShape.Text(entry) ?? entry?.ToJsonString() ?? "null";
        }
    }

    private static readonly HashSet<string> CallMembers = [
        "params", "result", "file", "errors", "requires", "idempotent", "keyRequired", "readOnly", "maxRequestBytes",
        "aliases", "tags", "sortKeys", "sortKeyFamilies", "maxSortLevels", "verb", "route", "bindings",
        // Which HTTP API the route belongs to: the document of that API says what is gone there.
        "httpApi"
    ];

    private static void CompareOperation(JsonObject before, JsonObject now, ContractReport report) {
        var traits = SchemaShape.Is(before, "idempotent") && SchemaShape.Is(now, "idempotent") ? ContractTraits.Idempotent : ContractTraits.None;
        SchemaComparer.Compare(before["params"], now["params"], ContractPosition.Params, Request, report.Add, traits);
        CompareAnswer(before, now, report);
        CompareErrors(before["errors"] as JsonObject ?? [], now["errors"] as JsonObject ?? [], report);
        // A route of an HTTP API is called by outsiders as well, who see a refusal and no hidden button.
        AccessComparer.Compare(before["requires"], now["requires"],
            now.ContainsKey("httpApi") ? ContractPosition.OutsiderRequest : ContractPosition.Params, "the call", report);

        if (SchemaShape.Is(now, "keyRequired") && !(SchemaShape.Is(before, "keyRequired") && SchemaShape.Is(before, "idempotent")))
            report.Add(ContractChangeKind.IdempotencyKeyRequired, ContractPosition.Params, "it");
        if (SchemaShape.Is(before, "idempotent") && !SchemaShape.Is(now, "idempotent"))
            report.Add(ContractChangeKind.IdempotencyRemoved, ContractPosition.Params, "it");
        if (SchemaShape.Is(before, "readOnly") && !SchemaShape.Is(now, "readOnly"))
            report.Add(ContractChangeKind.QueryBecameCommand, ContractPosition.Params, Request);

        CompareSort(before, now, report);
        CompareLimit("maxRequestBytes", before, now, report);
        CompareLimit("maxSortLevels", before, now, report);
        foreach (var member in before.Select(static entry => entry.Key).Union(now.Select(static entry => entry.Key)))
            if (!CallMembers.Contains(member) && !JsonNode.DeepEquals(before[member], now[member]))
                report.Add(ContractChangeKind.Other, ContractPosition.Params, "the operation", member);
    }

    private static void CompareEndpoint(JsonObject before, JsonObject now, ContractReport report) {
        CompareOperation(before, now, report);
        var (old, current) = (Address(before), Address(now));
        if (old != current)
            report.Add(ContractChangeKind.AddressChanged, ContractPosition.Params, "the route", detail: $"'{old}' to '{current}'");

        // Where a member travels. A parameter of the route is in the address already, whatever it is called.
        foreach (var (member, binding) in before["bindings"] as JsonObject ?? []) {
            if ((now["bindings"] as JsonObject)?[member] is not { } other || JsonNode.DeepEquals(binding, other)) continue;

            var (from, to) = (Place(binding), Place(other));
            if (from != to)
                report.Add(ContractChangeKind.AddressChanged, ContractPosition.Params, $"the place of '{member}' in the request",
                    detail: $"{from} to {to}");
        }

        if (before["bindings"] is null != now["bindings"] is null)
            report.Add(ContractChangeKind.AddressChanged, ContractPosition.Params, "the place of the members in the request",
                detail: before["bindings"] is null ? "the body to parts of the request" : "parts of the request to the body");

        static string Place(JsonNode? binding) {
            var place = SchemaShape.Text(binding?["in"]) ?? "";
            return place is "route" or "body" ? place : $"{place} '{SchemaShape.Text(binding?["name"])}'";
        }
    }

    // The verb and the route, with each parameter under the name of the member that fills it: a page fills in its own
    // copy of the route, so the name of the parameter may change.
    private static string Address(JsonObject endpoint) {
        var route = SchemaShape.Text(endpoint["route"]) ?? "";
        foreach (var (member, binding) in endpoint["bindings"] as JsonObject ?? [])
            if (SchemaShape.Text(binding?["in"]) == "route" && SchemaShape.Text(binding?["name"]) is { } name)
                route = route.Replace($"{{{name}}}", $"{{{member}}}", StringComparison.Ordinal)
                    .Replace($"{{{name}?}}", $"{{{member}?}}", StringComparison.Ordinal)
                    .Replace($"{{*{name}}}", $"{{*{member}}}", StringComparison.Ordinal);
        return $"{SchemaShape.Text(endpoint["verb"])} {route}";
    }

    private static void CompareAnswer(JsonObject before, JsonObject now, ContractReport report) {
        var (old, current) = (Form(before), Form(now));
        // A page that expects no body ignores one.
        if (old != current && old != "nothing")
            report.Add(ContractChangeKind.TypeChanged, ContractPosition.Answer, Answer, detail: $"{old} to {current}");
        SchemaComparer.Compare(before["result"], now["result"], ContractPosition.Answer, Answer, report.Add);

        static string Form(JsonObject call) {
            return SchemaShape.Is(call, "file") ? "a file" : call.ContainsKey("result") ? "JSON" : "nothing";
        }
    }

    private static void CompareErrors(JsonObject before, JsonObject now, ContractReport report) {
        foreach (var (code, entry) in now)
            if (!before.ContainsKey(code))
                report.Add(ContractChangeKind.ErrorAdded, ContractPosition.Answer, Answer, detail: $"'{code}'");
            else if (before[code] is JsonObject old && entry is JsonObject current) {
                var place = $"the data of the error code '{code}'";
                if (old.ContainsKey("data") && !current.ContainsKey("data"))
                    report.Add(ContractChangeKind.MemberRemoved, ContractPosition.Answer, $"the error code '{code}'", "data");
                SchemaComparer.Compare(old["data"], current["data"], ContractPosition.Answer, place, report.Add);
                foreach (var member in (string[])["kind", "decision"])
                    if (!JsonNode.DeepEquals(old[member], current[member]))
                        report.Add(ContractChangeKind.Other, ContractPosition.Answer, $"the error code '{code}'", member);
            }
    }

    private static void CompareSort(JsonObject before, JsonObject now, ContractReport report) {
        Compare("sortKeys", "key", "");
        Compare("sortKeyFamilies", "prefix", "…");

        void Compare(string list, string key, string suffix) {
            var current = now[list] as JsonArray ?? [];
            foreach (var entry in before[list] as JsonArray ?? []) {
                var name = SchemaShape.Text(entry?[key]);
                if (current.FirstOrDefault(other => SchemaShape.Text(other?[key]) == name) is not { } match)
                    report.Add(ContractChangeKind.SortKeyRemoved, ContractPosition.Params, "the call", detail: $"'{name}{suffix}'");
                else if (!JsonNode.DeepEquals(entry, match))
                    report.Add(ContractChangeKind.Other, ContractPosition.Params, "the operation", $"{list}.{name}");
            }
        }
    }

    private static void CompareLimit(string member, JsonObject before, JsonObject now, ContractReport report) {
        var (old, current) = (Number(before[member]), Number(now[member]));
        if (old == current) return;

        // Only what allows less is worth a word: a page that knows a smaller limit keeps to it.
        if (old is null || (current is not null && current < old))
            report.Add(ContractChangeKind.ValidationStricter, ContractPosition.Params, Request,
                detail: $"{member} {Show(old)} to {Show(current)}");

        static string Show(long? value) {
            return value?.ToString(CultureInfo.InvariantCulture) ?? "none";
        }
    }

    private static long? Number(JsonNode? node) {
        return node is JsonValue value && long.TryParse(value.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;
    }

    private static void CompareTopic(JsonObject before, JsonObject now, ContractReport report) {
        SchemaComparer.Compare(before["payload"], now["payload"], ContractPosition.Answer, "the event", report.Add);
        AccessComparer.Compare(before["requires"], now["requires"], ContractPosition.Answer, AccessComparer.Subscription, report);
        if (!JsonNode.DeepEquals(before["module"], now["module"]))
            report.Add(ContractChangeKind.Other, ContractPosition.Answer, "the event", "module");
    }
}
