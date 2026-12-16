using System.Text.Json;

namespace Elarion.AspNetCore.SchemaGeneration.Tool;

/// <summary>
/// A UI package whose module schema the tool writes next to its <c>package.json</c> (ADR-0214): the folder, the module
/// its marker <c>"elarion": { "module": "&lt;name&gt;" }</c> names, and the schema file.
/// </summary>
internal sealed record UiPackage(string Folder, string Module, string SchemaPath) {
    public const string SchemaFileName = "rpc-schema.json";

    /// <summary>
    /// Reads every folder's marker before the host is loaded, so a misconfigured package fails fast and names its folder.
    /// </summary>
    public static IReadOnlyList<UiPackage> ReadAll(IReadOnlyList<string> folders) {
        var packages = new List<UiPackage>(folders.Count);
        foreach (var folder in folders) {
            var package = Read(Path.GetFullPath(folder));
            if (packages.FirstOrDefault(p => string.Equals(p.Module, package.Module, StringComparison.Ordinal)) is { } other)
                throw new InvalidOperationException(
                    $"UI packages '{other.Folder}' and '{package.Folder}' both name module '{package.Module}'; a module has one UI package.");

            packages.Add(package);
        }

        return packages;
    }

    private static UiPackage Read(string folder) {
        var manifestPath = Path.Combine(folder, "package.json");
        if (!File.Exists(manifestPath))
            throw new InvalidOperationException($"UI package '{folder}' has no package.json.");

        JsonDocument manifest;
        try {
            manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        }
        catch (JsonException ex) {
            throw new InvalidOperationException($"UI package '{folder}': package.json is not valid JSON ({ex.Message}).", ex);
        }

        using (manifest) {
            if (manifest.RootElement.ValueKind != JsonValueKind.Object
                || !manifest.RootElement.TryGetProperty("elarion", out var elarion)
                || elarion.ValueKind != JsonValueKind.Object
                || !elarion.TryGetProperty("module", out var module)
                || module.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(module.GetString()))
                throw new InvalidOperationException(
                    $"UI package '{folder}': package.json has no marker naming its module. Add \"elarion\": {{ \"module\": \"<name>\" }}.");

            return new UiPackage(folder, module.GetString()!, Path.Combine(folder, SchemaFileName));
        }
    }
}
