using System.Text.Json.Nodes;

namespace Elarion.Schema.Contracts;

/// <summary>
/// Finds what a caller of the last release has to hold in addition: every demand of the current <c>requires</c> that the
/// released one does not imply. That a call asks for less is no change for anybody.
/// </summary>
internal static class AccessComparer {
    /// <summary>The place of a topic's demands, which a text treats in its own way: a refusal ends the whole stream.</summary>
    public const string Subscription = "a subscription";

    public static void Compare(JsonNode? released, JsonNode? current, ContractPosition position, string place, ContractReport report) {
        var before = released as JsonObject ?? [];
        var now = current as JsonObject ?? [];
        if (JsonNode.DeepEquals(before, now)) return;

        var held = Names(before, "permissions");
        var roles = Names(before, "roles");
        var choices = Lists(before);
        if (Is(now, "authenticated") && !Is(before, "authenticated")) Add("a sign-in");
        foreach (var permission in Names(now, "permissions").Except(held)) Add($"the permission '{permission}'");
        // One of several is enough: implied when the caller held one of them, or one of a smaller choice.
        foreach (var choice in Lists(now))
            if (!choice.Overlaps(held) && !choices.Any(smaller => smaller.IsSubsetOf(choice)))
                Add($"one of the permissions {string.Join(", ", choice.Select(static permission => $"'{permission}'"))}");
        foreach (var role in Names(now, "roles").Except(roles)) Add($"the role '{role}'");
        foreach (var entry in now["memberPermissions"] as JsonArray ?? [])
            if (!(before["memberPermissions"] as JsonArray ?? []).Any(other => JsonNode.DeepEquals(entry, other)))
                Add($"a permission for each value of '{string.Join('.', (entry?["member"] as JsonArray ?? []).Select(SchemaShape.Text))}'");
        if (Is(now, "serverChecks") && !Is(before, "serverChecks")) Add("a policy, a claim or a right to the resource");

        void Add(string demand) {
            report.Add(ContractChangeKind.AccessStricter, position, place, detail: demand);
        }
    }

    private static HashSet<string> Names(JsonObject requires, string member) {
        return requires[member] is JsonArray names ? [.. names.Select(SchemaShape.Text).OfType<string>()] : [];
    }

    private static List<HashSet<string>> Lists(JsonObject requires) {
        return requires["anyOfPermissions"] is JsonArray lists
            ? [.. lists.OfType<JsonArray>().Select(static list => list.Select(SchemaShape.Text).OfType<string>().ToHashSet(StringComparer.Ordinal))]
            : [];
    }

    private static bool Is(JsonObject requires, string flag) {
        return requires[flag] is JsonValue value && value.TryGetValue<bool>(out var set) && set;
    }
}
