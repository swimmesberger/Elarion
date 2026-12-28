using System.Text.Json.Nodes;
using Elarion.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.AspNetCore.SchemaGeneration.Tool;

/// <summary>
/// Tells the modules that come in a NuGet package from the application's own: the package of the module's assembly, read
/// from the application's <c>.deps.json</c>, which lists each assembly under the library it comes from. A module built from a
/// project, as in the repository of a suite, is the application's own.
/// </summary>
internal static class PackagedModules {
    public static IReadOnlyDictionary<string, string> Read(IServiceProvider services, string assemblyPath) {
        var modules = new Dictionary<string, string>(StringComparer.Ordinal);
        if (services.GetService<ElarionCompositionDescription>() is not { } composition) return modules;

        var packages = PackagesByAssembly(Path.ChangeExtension(assemblyPath, ".deps.json"));
        foreach (var module in composition.Modules)
            if (packages.TryGetValue(module.Assembly.Name, out var package))
                modules[module.Name] = package;

        return modules;
    }

    private static Dictionary<string, string> PackagesByAssembly(string depsPath) {
        var packages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(depsPath) || JsonNode.Parse(File.ReadAllText(depsPath)) is not JsonObject deps) return packages;

        var libraries = deps["libraries"] as JsonObject;
        foreach (var (_, target) in deps["targets"] as JsonObject ?? [])
            foreach (var (library, entry) in target as JsonObject ?? [])
                if ((string?)libraries?[library]?["type"] == "package")
                    foreach (var (file, _) in entry?["runtime"] as JsonObject ?? [])
                        packages[Path.GetFileNameWithoutExtension(file)] = library.Split('/')[0];

        return packages;
    }
}
