using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// Shared full-fidelity discovery for <c>[AppModule]</c> declarations (attribute arguments, convention-hook
/// probes) and <c>[ModuleEndpoints]</c> contributors, consumed by
/// <see cref="ElarionManifestGenerator"/> (publishing into the assembly manifest) and
/// <see cref="AppModuleDiscoveryGenerator"/> (reading the bootstrapper compilation itself), so the two
/// discoveries cannot drift. Distinct from <see cref="ModuleProviders"/>, whose lightweight
/// <c>ModuleScanner.Module</c> model (name + namespace only) serves the scope-matching generators.
/// </summary>
internal static class AppModuleDiscovery {
    /// <summary>Reads one <c>[AppModule]</c> declaration into the manifest module model.</summary>
    public static ElarionManifest.Module? CreateModule(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type)
            return null;

        foreach (var attr in ctx.Attributes) {
            if (attr.ConstructorArguments.Length == 0 || attr.ConstructorArguments[0].Value is not string moduleName)
                continue;

            // The dependencies are derived from the types the module's types inject (ADR-0140), in a later stage.
            return new ElarionManifest.Module(
                moduleName,
                type.ContainingNamespace?.ToDisplayString() ?? string.Empty,
                type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                EquatableArray<string>.Empty,
                HasStaticMethod(type, "ConfigureServices", 2),
                HasStaticMethod(type, "MapEndpoints", 1),
                HasStaticMethod(type, "ConfigureEndpointGroup", 1),
                ReadSchema(attr),
                ReadDatabase(attr),
                ReadDatabaseParts(type),
                HttpEndpointEmission.ReadHttpApi(type),
                ReadOptIn(attr));
        }

        return null;
    }

    // The module's declared schema (ADR-0143); a blank value is no schema.
    private static string? ReadSchema(AttributeData attribute) {
        foreach (var argument in attribute.NamedArguments)
            if (argument.Key == "Schema" && argument.Value.Value is string schema && schema.Trim().Length > 0)
                return schema;

        return null;
    }

    // Whether a host has to name the module to compose it (ADR-0317).
    private static bool ReadOptIn(AttributeData attribute) {
        foreach (var argument in attribute.NamedArguments)
            if (argument.Key == "OptIn" && argument.Value.Value is bool optIn)
                return optIn;

        return false;
    }

    /// <summary>
    /// The database an <c>[AppModule]</c> names (ADR-0209), as the name of its <c>ElarionDatabaseKind</c> member, or
    /// <see langword="null"/> where the attribute does not set it.
    /// </summary>
    public static string? ReadDatabase(AttributeData attribute) {
        foreach (var argument in attribute.NamedArguments)
            if (argument.Key == "Database" && argument.Value.Value is int kind)
                return DatabaseKindName(kind);

        return null;
    }

    // The [ModuleDatabasePart] attributes of a module class, in declaration order (ADR-0209).
    private static EquatableArray<ElarionManifest.DatabasePart> ReadDatabaseParts(INamedTypeSymbol type) {
        var parts = new List<ElarionManifest.DatabasePart>();
        foreach (var attribute in type.GetAttributes()) {
            if (attribute.AttributeClass?.ToDisplayString() != ElarionGeneratorConventions.ModuleDatabasePartAttribute
                || attribute.ConstructorArguments.Length != 2
                || attribute.ConstructorArguments[0].Value is not int kind
                || attribute.ConstructorArguments[1].Value is not string assembly)
                continue;

            string? publicKey = null;
            foreach (var argument in attribute.NamedArguments)
                if (argument.Key == "PublicKey" && argument.Value.Value is string key)
                    publicKey = key;

            parts.Add(new ElarionManifest.DatabasePart(DatabaseKindName(kind), assembly, publicKey));
        }

        return parts.ToEquatableArray();
    }

    // The members of ElarionDatabaseKind; a value the generator does not know keeps its number, emitted as a cast.
    private static string DatabaseKindName(int kind) {
        return kind switch {
            0 => "PostgreSql",
            1 => "Sqlite",
            2 => "InMemory",
            _ => kind.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
    }

    /// <summary>The C# expression of a database kind <see cref="ReadDatabase"/> returned.</summary>
    public static string DatabaseKindExpression(string kind) {
        const string Enum = "global::Elarion.Abstractions.Hosting.ElarionDatabaseKind";
        return kind.Length > 0 && char.IsDigit(kind[0]) ? $"({Enum}){kind}" : $"{Enum}.{kind}";
    }

    /// <summary>
    /// Reads one <c>[ModuleEndpoints]</c> contributor: the named module plus which convention hooks the class
    /// declares. Hook-less contributors are still returned (both flags <c>false</c>) so each caller applies its
    /// own policy — the manifest generator reports ELMOD005, the bootstrapper drops them silently.
    /// </summary>
    public static ElarionManifest.ModuleEndpoints? CreateModuleEndpoints(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type)
            return null;

        foreach (var attr in ctx.Attributes) {
            if (attr.ConstructorArguments.Length == 0 ||
                attr.ConstructorArguments[0].Value is not string moduleName ||
                moduleName.Length == 0)
                continue;

            return new ElarionManifest.ModuleEndpoints(
                moduleName,
                type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                HasStaticMethod(type, "MapEndpoints", 1),
                HasStaticMethod(type, "ConfigureEndpointGroup", 1));
        }

        return null;
    }

    /// <summary>
    /// Whether <paramref name="type"/> declares a static <paramref name="name"/> method taking exactly
    /// <paramref name="paramCount"/> parameters — the convention-hook probe shared by every module discovery, so
    /// the manifest, the bootstrapper, and the per-module defaults skeleton agree on what a hook looks like.
    /// </summary>
    public static bool HasStaticMethod(INamedTypeSymbol type, string name, int paramCount) {
        foreach (var member in type.GetMembers(name))
            if (member is IMethodSymbol { IsStatic: true } method && method.Parameters.Length == paramCount)
                return true;

        return false;
    }
}
