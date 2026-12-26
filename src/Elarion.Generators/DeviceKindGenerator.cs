using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Registers the classes with <c>[DeviceKind]</c> (spec 0112, FR-001 to FR-003): one <c>DeviceKindDescriptor</c> per kind,
/// as content of its module, so a kind is declared only while its module is switched on. A declaration that cannot be used
/// is <c>ELDEV001</c>; two assemblies that declare one kind are refused at the host's start.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class DeviceKindGenerator : IIncrementalGenerator {
    internal const string DeviceKindAttributeMetadataName = "Elarion.Devices.DeviceKindAttribute";
    internal const string DeviceKindInterfaceMetadataName = "Elarion.Devices.IDeviceKind`1";

    private const string Descriptor = "global::Elarion.Devices.DeviceKindDescriptor";

    private static readonly TimeSpan ShortestLimit = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LongestLimit = TimeSpan.FromDays(90);

    private static readonly DiagnosticDescriptor InvalidDeviceKind = new(
        "ELDEV001",
        "[DeviceKind] cannot be used",
        "Device kind '{0}' cannot be used: {1}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private sealed record KindInfo(
        string Name,
        string Namespace,
        string TypeFqn,
        string StatusFqn,
        long? OfflineAfterTicks,
        LocationInfo Location);

    // A discovered class: a registration model or the diagnostics that rejected it.
    private sealed record KindResult(KindInfo? Kind, EquatableArray<DiagnosticInfo> Diagnostics);

    private static class TrackingNames {
        public const string Kinds = "DeviceKinds";
        public const string Combined = "DeviceKindsCombined";
    }

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var results = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                DeviceKindAttributeMetadataName,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => CreateResult(ctx))
            .Where(static result => result is not null)
            .Select(static (result, _) => result!)
            .Collect()
            .WithTrackingName(TrackingNames.Kinds);

        var modules = ModuleProviders.CollectModules(context);
        var enabled = ModuleProviders.GenerationEnabled(context);
        var combined = results.Combine(modules).Combine(enabled).WithTrackingName(TrackingNames.Combined);

        context.RegisterSourceOutput(combined, static (spc, source) => {
            var ((results, modules), enabled) = source;
            if (!enabled) return;

            var kinds = new List<KindInfo>();
            foreach (var result in results) {
                foreach (var diagnostic in result.Diagnostics)
                    spc.ReportDiagnostic(diagnostic.ToDiagnostic());

                if (result.Kind is not null) kinds.Add(result.Kind);
            }

            Emit(spc, modules, kinds);
        });
    }

    private static KindResult? CreateResult(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type || ctx.Attributes.Length == 0) return null;

        var attribute = ctx.Attributes[0];
        var name = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
        string? offlineAfter = null;
        foreach (var named in attribute.NamedArguments)
            if (named.Key == "OfflineAfter")
                offlineAfter = named.Value.Value as string;

        var location = (ctx.TargetNode as TypeDeclarationSyntax)?.Identifier.GetLocation();
        var contracts = type.AllInterfaces
            .Where(static contract => IsKindInterface(contract))
            .ToList();
        var limit = offlineAfter is null ? null : HandlerRegistrationGenerator.ParseDuration(offlineAfter.Trim());
        var problem = NameProblem(name) ?? TypeProblem(type, contracts.Count) ?? LimitProblem(offlineAfter, limit);
        if (problem is not null)
            return new KindResult(null,
                ImmutableArray.Create(DiagnosticInfo.Create(InvalidDeviceKind, location, name ?? type.Name, problem)));

        return new KindResult(new KindInfo(
            name!,
            type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty,
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            contracts[0].TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            limit?.Ticks,
            LocationInfo.From(location)), EquatableArray<DiagnosticInfo>.Empty);
    }

    internal static bool IsKindInterface(INamedTypeSymbol contract) {
        return contract is { Name: "IDeviceKind", Arity: 1, ContainingType: null }
               && contract.ContainingNamespace.ToDisplayString() == "Elarion.Devices";
    }

    // The form of spec 0111 FR-002, which DeviceService checks at run time.
    private static string? NameProblem(string? name) {
        if (name is null || name.Length == 0 || name.Length > 64 || name[0] < 'a' || name[0] > 'z'
            || name.Any(static c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.')))
            return "a kind is 1 to 64 lowercase letters, digits, '-' and '.', starting with a letter";

        return null;
    }

    private static string? TypeProblem(INamedTypeSymbol type, int contracts) {
        if (type.TypeKind != TypeKind.Class || type.TypeParameters.Length > 0) return "it is not on a class without type parameters";

        for (var current = type; current is not null; current = current.ContainingType)
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal
                or Accessibility.ProtectedOrInternal))
                return "its class is private or protected; make it public or internal, so the generated registration can name it";

        return contracts switch {
            0 => "its class does not implement IDeviceKind<TStatus>, which says the type of its status",
            1 => null,
            _ => "its class implements IDeviceKind<TStatus> more than once; a kind has one type of status"
        };
    }

    private static string? LimitProblem(string? text, TimeSpan? limit) {
        if (text is null) return null;
        if (limit is not { } duration)
            return $"OfflineAfter '{text}' cannot be read; use a time span (\"00:05:00\") or a number with s, m, h or d (\"5m\")";

        return duration < ShortestLimit || duration > LongestLimit
            ? $"OfflineAfter '{text}' is not between one minute and 90 days"
            : null;
    }

    private static void Emit(SourceProductionContext spc, IReadOnlyList<ModuleScanner.Module> modules,
        IReadOnlyList<KindInfo> kinds) {
        var byModule = new Dictionary<ModuleScanner.Module, List<KindInfo>>();
        foreach (var group in kinds.GroupBy(static kind => kind.Name, StringComparer.Ordinal)) {
            var declared = group.GroupBy(static kind => kind.TypeFqn, StringComparer.Ordinal)
                .Select(static same => same.First())
                .OrderBy(static kind => kind.TypeFqn, StringComparer.Ordinal)
                .ToList();
            if (declared.Count > 1) {
                foreach (var kind in declared)
                    spc.ReportDiagnostic(DiagnosticInfo.Create(InvalidDeviceKind, kind.Location, kind.Name,
                        "more than one class declares it: "
                        + string.Join(", ", declared.Select(static other => other.TypeFqn.Replace("global::", string.Empty))))
                        .ToDiagnostic());
                continue;
            }

            if (ModuleScanner.FindBest(declared[0].Namespace, modules) is not { } module) {
                spc.ReportDiagnostic(DiagnosticInfo.Create(InvalidDeviceKind, declared[0].Location, declared[0].Name,
                    "its namespace is under no [AppModule]; a kind is registered with its module, so move it into a module's "
                    + "namespace").ToDiagnostic());
                continue;
            }

            if (!byModule.TryGetValue(module, out var list)) {
                list = [];
                byModule[module] = list;
            }

            list.Add(declared[0]);
        }

        foreach (var pair in byModule.OrderBy(static pair => pair.Key.Name, StringComparer.Ordinal)) {
            var module = pair.Key;
            var className = $"{module.Name}DeviceKindExtensions";
            var methodName = $"Add{module.Name}DeviceKinds";
            var ordered = pair.Value.OrderBy(static kind => kind.Name, StringComparer.Ordinal).ToList();
            spc.AddSource($"{className}.g.cs",
                SourceText.From(Registration(module.Namespace, className, methodName, ordered), Encoding.UTF8));

            var prefix = module.Namespace.Length > 0 ? $"global::{module.Namespace}." : "global::";
            ModuleDefaultsEmitter.EmitFiller(spc, module.Namespace, module.TypeName,
                ModuleDefaultsEmitter.AddDeviceKindsMethod, "DeviceKinds", $"{prefix}{className}.{methodName}(services);");
        }
    }

    private static string Registration(string ns, string className, string methodName, IReadOnlyList<KindInfo> kinds) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.DeviceKindGenerator");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine();
        if (ns.Length > 0) {
            sb.AppendLine($"namespace {ns};");
            sb.AppendLine();
        }

        sb.AppendLine($"public static class {className}");
        sb.AppendLine("{");
        sb.AppendLine(
            $"    public static {ModuleDefaultsEmitter.ServiceCollectionFqn} {methodName}(this {ModuleDefaultsEmitter.ServiceCollectionFqn} services)");
        sb.AppendLine("    {");
        foreach (var kind in kinds) {
            sb.AppendLine($"        services.AddSingleton(new {Descriptor}");
            sb.AppendLine("        {");
            sb.AppendLine($"            Name = {SourceLiterals.String(kind.Name)},");
            sb.AppendLine($"            Type = typeof({kind.TypeFqn}),");
            sb.AppendLine($"            StatusType = typeof({kind.StatusFqn}),");
            if (kind.OfflineAfterTicks is { } ticks)
                sb.AppendLine(
                    $"            OfflineAfter = new global::System.TimeSpan({ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)}L),");
            sb.AppendLine("        });");
        }

        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }
}
