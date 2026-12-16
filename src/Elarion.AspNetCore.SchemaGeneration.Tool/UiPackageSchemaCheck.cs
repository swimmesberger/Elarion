using System.Text.Json;
using System.Text.Json.Nodes;

namespace Elarion.AspNetCore.SchemaGeneration.Tool;

/// <summary>
/// Checks a UI package copied from a module's package against the schema of the module the host composes (ADR-0215).
/// The copy's <c>rpc-schema.json</c> is the schema its client was generated from; it must equal the host's export of
/// the module, apart from the prefix, which the client takes from the shell's transport.
/// </summary>
internal static class UiPackageSchemaCheck {
    public static void Check(UiPackage package, string moduleSchemaJson) {
        if (!File.Exists(package.SchemaPath))
            throw new InvalidOperationException(
                $"UI package '{package.Folder}' has no {UiPackage.SchemaFileName}, so its client cannot be checked against module '{package.Module}'.");

        JsonObject shipped;
        try {
            shipped = JsonNode.Parse(File.ReadAllText(package.SchemaPath)) as JsonObject
                      ?? throw new InvalidOperationException($"UI package '{package.Folder}': {UiPackage.SchemaFileName} is not a JSON object.");
        }
        catch (JsonException ex) {
            throw new InvalidOperationException($"UI package '{package.Folder}': {UiPackage.SchemaFileName} is not valid JSON ({ex.Message}).", ex);
        }

        var composed = (JsonObject)JsonNode.Parse(moduleSchemaJson)!;
        if (Difference(shipped, composed) is { } difference)
            throw new InvalidOperationException(
                $"UI package '{package.Folder}' was built against another schema of module '{package.Module}' than the host composes: " +
                $"{difference}. The module's package carries a UI package generated from an older or newer schema; pack the module " +
                "with its UI package generated from the module's current schema.");
    }

    /// <summary>The first difference between the two schemas, ignoring the prefix; null when they agree.</summary>
    internal static string? Difference(JsonObject shipped, JsonObject composed) {
        var shippedMethods = shipped["methods"] as JsonObject ?? [];
        var composedMethods = composed["methods"] as JsonObject ?? [];
        foreach (var name in shippedMethods.Select(static m => m.Key).Union(composedMethods.Select(static m => m.Key)).Order(StringComparer.Ordinal)) {
            var inShipped = shippedMethods.TryGetPropertyValue(name, out var shippedMethod);
            var inComposed = composedMethods.TryGetPropertyValue(name, out var composedMethod);
            if (!inComposed) return $"operation '{name}' is in the UI package's schema and not in the host's";
            if (!inShipped) return $"operation '{name}' is in the host's schema and not in the UI package's";
            if (!JsonNode.DeepEquals(shippedMethod, composedMethod)) return $"operation '{name}' differs";
        }

        foreach (var (key, value) in composed) {
            if (key is "prefix" or "methods") continue;
            if (!JsonNode.DeepEquals(shipped[key], value)) return $"'{key}' differs";
        }

        foreach (var (key, _) in shipped) {
            if (key is "prefix" or "methods") continue;
            if (!composed.ContainsKey(key)) return $"'{key}' is in the UI package's schema and not in the host's";
        }

        return null;
    }
}
