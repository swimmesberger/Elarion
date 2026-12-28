using System.Text.Json;
using System.Text.Json.Nodes;

namespace Elarion.Schema.Contracts;

/// <summary>Collects the changes of one contract; what the table calls fine is left out.</summary>
internal sealed class ContractReport(ContractIdentity contract, List<ContractChange> changes, ContractBlock? block = null) {
    public ContractIdentity Contract => contract;

    public void Add(ContractFinding finding) {
        if (finding.Level == ContractLevel.Fine) return;

        changes.Add(new ContractChange(contract, finding with {
            KeepName = block?.KeepName?.Invoke(contract.Name), NewVersion = block?.NewVersion
        }));
    }

    public void Add(
        ContractChangeKind kind, ContractPosition position, string place, string path = "", string detail = "",
        ContractTraits traits = ContractTraits.None) {
        Add(new ContractFinding {
            Kind = kind, Position = position, Place = place, Path = path, Detail = detail, Traits = traits
        });
    }
}

/// <summary>
/// An object of a contracts document that holds one entry per contract, by name: <c>methods</c>, <c>events</c>,
/// <c>capabilities.sections</c>.
/// </summary>
internal sealed record ContractBlock {
    /// <summary>The kind as a person reads it: <c>Operation</c>.</summary>
    public required string Kind { get; init; }

    /// <summary>The members that lead to the object, from the root.</summary>
    public required string[] Path { get; init; }

    /// <summary>Who still uses an entry that is gone.</summary>
    public required ContractPosition Position { get; init; }

    /// <summary>What keeps an entry that was renamed, by its name; the words for the position when it is not set.</summary>
    public Func<string, string>? KeepName { get; init; }

    /// <summary>What an outsider gets instead of a changed shape; a new version of the API when it is not set.</summary>
    public string? NewVersion { get; init; }

    /// <summary>Compares two entries: the released one and the one it is now.</summary>
    public required Action<JsonObject, JsonObject, ContractReport> Compare { get; init; }

    /// <summary>The entries of a document, or an empty object.</summary>
    public JsonObject Entries(JsonObject document) {
        JsonNode? node = document;
        foreach (var member in Path) node = (node as JsonObject)?[member];
        return node as JsonObject ?? [];
    }

    public static ContractIdentity Identify(string kind, string name, JsonNode? entry) {
        return new ContractIdentity(kind, name, SchemaShape.Text((entry as JsonObject)?["module"]));
    }

    /// <summary>The former names an entry still answers to.</summary>
    public static IReadOnlyList<string> Aliases(JsonNode? entry) {
        return (entry as JsonObject)?["aliases"] is JsonArray names ? [.. names.Select(SchemaShape.Text).OfType<string>()] : [];
    }

    /// <summary>The name under which a released contract lives on: its own, or the one that declares it as a former name.</summary>
    public static string? Successor(string name, JsonObject current) {
        if (current.ContainsKey(name)) return name;

        foreach (var (candidate, entry) in current)
            if (Aliases(entry).Contains(name, StringComparer.Ordinal))
                return candidate;

        return null;
    }
}

/// <summary>
/// Compares two contracts documents of the same format, the released and the current one, entry by entry (spec 0161, FR-001
/// to FR-004). It reads nothing but the two documents.
/// </summary>
internal static class ContractComparer {
    /// <summary>The notes and breaks between two operation schemas (<c>rpc-schema.json</c>).</summary>
    public static IReadOnlyList<ContractChange> CompareOperations(JsonObject released, JsonObject current) {
        var changes = new List<ContractChange>();
        CompareBlocks(released, current, OperationContracts.Blocks, changes);
        OperationContracts.CompareRest(released, current, changes);
        return changes;
    }

    /// <summary>The notes and breaks between two descriptions of what is stored (<c>stored-schema.json</c>).</summary>
    public static IReadOnlyList<ContractChange> CompareStored(JsonObject released, JsonObject current) {
        var changes = new List<ContractChange>();
        CompareBlocks(released, current, StoredContractBlocks.Of(released, current), changes);
        return changes;
    }

    /// <summary>The notes and breaks between two OpenAPI documents of the HTTP API <paramref name="name"/>.</summary>
    public static IReadOnlyList<ContractChange> CompareHttpApi(string name, JsonObject released, JsonObject current) {
        var changes = new List<ContractChange>();
        HttpApiContracts.Compare(released, current, new ContractReport(new ContractIdentity("HTTP API", name), changes));
        return changes;
    }

    private static void CompareBlocks(
        JsonObject released, JsonObject current, IReadOnlyList<ContractBlock> blocks, List<ContractChange> changes) {
        foreach (var block in blocks) {
            var now = block.Entries(current);
            foreach (var (name, entry) in block.Entries(released)) {
                if (entry is not JsonObject before) continue;

                var report = new ContractReport(ContractBlock.Identify(block.Kind, name, before), changes, block);
                if (ContractBlock.Successor(name, now) is not { } successor || now[successor] is not JsonObject after) {
                    report.Add(ContractChangeKind.ContractRemoved, block.Position, "");
                    continue;
                }

                block.Compare(before, after, report);
                foreach (var alias in ContractBlock.Aliases(before))
                    if (alias != successor && !ContractBlock.Aliases(after).Contains(alias, StringComparer.Ordinal))
                        report.Add(ContractChangeKind.FormerNameDropped, block.Position, "",
                            detail: now.ContainsKey(alias) ? $"'{alias}', which is another contract now" : $"'{alias}'");
            }
        }
    }

    /// <summary>
    /// The released document with the entries <paramref name="accepts"/> names taken from the current one, and every other
    /// entry as it was (spec 0161, FR-012). Accepting each contract that way gives the current document, member for member.
    /// </summary>
    public static JsonObject Merge(
        JsonObject released, JsonObject current, IReadOnlyList<ContractBlock> blocks, Func<ContractIdentity, bool> accepts) {
        var merged = new JsonObject();
        var top = blocks.ToLookup(static block => block.Path[0]);
        // The order the export writes the members in: the current document's, then what only the released one has.
        foreach (var member in current.Select(static entry => entry.Key).Union(released.Select(static entry => entry.Key))) {
            JsonNode? value;
            if (top[member].FirstOrDefault(static block => block.Path.Length == 1) is { } block) {
                value = MergeEntries(block, released, current, accepts);
                // The export leaves out a block without an entry, except the operations.
                if (value is JsonObject { Count: 0 } && !current.ContainsKey(member)) continue;
            }
            else {
                var source = OperationContracts.IsNoPromise(member) || accepts(OperationContracts.RestOf(member)) ? current : released;
                value = source[member]?.DeepClone();
                foreach (var nested in top[member]) {
                    var entries = MergeEntries(nested, released, current, accepts);
                    if (value is JsonObject parent) {
                        parent.Remove(nested.Path[1]);
                        if (entries.Count > 0) parent[nested.Path[1]] = entries;
                    }
                    else if (entries.Count > 0) {
                        value = new JsonObject { [nested.Path[1]] = entries };
                    }
                }

                if (value is null or JsonObject { Count: 0 }) continue;
            }

            merged[member] = value;
        }

        return merged;
    }

    private static JsonObject MergeEntries(
        ContractBlock block, JsonObject released, JsonObject current, Func<ContractIdentity, bool> accepts) {
        var before = block.Entries(released);
        var now = block.Entries(current);
        // A renamed contract is accepted by either name, and then both change: the old one goes and the new one comes.
        var accepted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, entry) in now)
            if (accepts(ContractBlock.Identify(block.Kind, name, entry))
                || ContractBlock.Aliases(entry).Any(alias => before.ContainsKey(alias) && !now.ContainsKey(alias)
                                                             && accepts(ContractBlock.Identify(block.Kind, alias, before[alias])))) {
                accepted.Add(name);
                accepted.UnionWith(ContractBlock.Aliases(entry).Where(alias => !now.ContainsKey(alias)));
            }

        foreach (var (name, entry) in before)
            if (accepts(ContractBlock.Identify(block.Kind, name, entry)))
                accepted.Add(name);

        var merged = new JsonObject();
        foreach (var name in before.Select(static entry => entry.Key).Union(now.Select(static entry => entry.Key))
                     .Order(StringComparer.Ordinal))
            if ((accepted.Contains(name) ? now : before)[name] is { } entry)
                merged[name] = entry.DeepClone();

        return merged;
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>A document in the form the export writes it.</summary>
    public static string Write(JsonObject document) {
        return document.ToJsonString(Indented);
    }
}
