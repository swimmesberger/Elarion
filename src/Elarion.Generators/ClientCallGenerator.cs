using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Registers the records with <c>[ClientCall]</c> (spec 0133, FR-001): one <c>ClientCallDescriptor</c> per call, as content of
/// its module. A declaration that cannot be used is <c>ELCALL001</c>; two assemblies that declare one name are refused at the
/// host's start.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ClientCallGenerator : IIncrementalGenerator {
    internal const string ClientCallAttributeMetadataName = "Elarion.Abstractions.Connections.ClientCallAttribute";

    private const string Descriptor = "global::Elarion.Abstractions.Connections.ClientCallDescriptor";

    private static readonly TimeSpan Shortest = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Default = TimeSpan.FromSeconds(10);

    private static readonly DiagnosticDescriptor InvalidClientCall = new(
        "ELCALL001",
        "[ClientCall] cannot be used",
        "Client call '{0}' cannot be used: {1}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private sealed record CallInfo(
        string Name,
        string Namespace,
        string TypeFqn,
        string ResultFqn,
        long TimeoutTicks,
        LocationInfo Location);

    // A discovered record: a registration model or the diagnostics that rejected it.
    private sealed record CallResult(CallInfo? Call, EquatableArray<DiagnosticInfo> Diagnostics);

    private static class TrackingNames {
        public const string Calls = "ClientCalls";
        public const string Combined = "ClientCallsCombined";
    }

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var results = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ClientCallAttributeMetadataName,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => CreateResult(ctx))
            .Where(static result => result is not null)
            .Select(static (result, _) => result!)
            .Collect()
            .WithTrackingName(TrackingNames.Calls);

        var modules = ModuleProviders.CollectModules(context);
        var enabled = ModuleProviders.GenerationEnabled(context);
        var combined = results.Combine(modules).Combine(enabled).WithTrackingName(TrackingNames.Combined);

        context.RegisterSourceOutput(combined, static (spc, source) => {
            var ((results, modules), enabled) = source;
            if (!enabled) return;

            var calls = new List<CallInfo>();
            foreach (var result in results) {
                foreach (var diagnostic in result.Diagnostics)
                    spc.ReportDiagnostic(diagnostic.ToDiagnostic());

                if (result.Call is not null) calls.Add(result.Call);
            }

            Emit(spc, modules, calls);
        });
    }

    private static CallResult? CreateResult(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type || ctx.Attributes.Length == 0) return null;

        var attribute = ctx.Attributes[0];
        var name = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
        string? timeout = null;
        foreach (var named in attribute.NamedArguments)
            if (named.Key == "Timeout")
                timeout = named.Value.Value as string;

        var location = (ctx.TargetNode as TypeDeclarationSyntax)?.Identifier.GetLocation();
        var contracts = type.AllInterfaces.Where(IsCallInterface).ToList();
        var time = timeout is null ? Default : HandlerRegistrationGenerator.ParseDuration(timeout.Trim());
        var problem = NameProblem(name) ?? TypeProblem(type, contracts) ?? TimeoutProblem(timeout, time);
        if (problem is not null)
            return new CallResult(null,
                ImmutableArray.Create(DiagnosticInfo.Create(InvalidClientCall, location, name ?? type.Name, problem)));

        return new CallResult(new CallInfo(
            name!,
            type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty,
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            contracts[0].TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            time!.Value.Ticks,
            LocationInfo.From(location)), EquatableArray<DiagnosticInfo>.Empty);
    }

    internal static bool IsCallInterface(INamedTypeSymbol contract) {
        return contract is { Name: "IClientCall", ContainingType: null, Arity: 1 }
               && contract.ContainingNamespace.ToDisplayString() == "Elarion.Abstractions.Connections";
    }

    /// <summary>Whether a call has no result: nothing of it is read or written as JSON then.</summary>
    internal static bool IsUnit(ITypeSymbol result) {
        return result.ToDisplayString() == "Elarion.Abstractions.Results.Unit";
    }

    private static string? NameProblem(string? name) {
        if (!DeviceKindGenerator.IsName(name))
            return "a name is 1 to 64 lowercase letters, digits, '-' and '.', starting with a letter";
        return name!.StartsWith("device.", StringComparison.Ordinal) || name.StartsWith("devices.", StringComparison.Ordinal)
            ? "names that start with 'device.' or 'devices.' belong to the device protocol"
            : null;
    }

    private static string? TypeProblem(INamedTypeSymbol type, IReadOnlyList<INamedTypeSymbol> contracts) {
        if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.TypeParameters.Length > 0)
            return "it is not on a record or class that can be created and has no type parameters";
        if (!DeviceKindGenerator.IsNameable(type))
            return "its class is private, protected or file-local; make it public or internal, so the generated registration can name it";
        return contracts.Count switch {
            0 => "it does not implement IClientCall<TResult>, which says what the client answers",
            1 => contracts[0].TypeArguments[0] is INamedTypeSymbol result && !DeviceKindGenerator.IsNameable(result)
                ? $"{result.Name} is private, protected or file-local; make it public or internal, so the generated registration can name it"
                : null,
            _ => "it implements IClientCall<TResult> more than once; a call has one type of answer"
        };
    }

    private static string? TimeoutProblem(string? text, TimeSpan? value) {
        if (text is null) return null;
        if (value is not { } duration)
            return $"Timeout '{text}' cannot be read; use a time span (\"00:00:15\") or a number with s or m (\"15s\")";

        return duration < Shortest || duration > Longest ? $"Timeout '{text}' is not between one and 60 seconds" : null;
    }

    private static void Emit(SourceProductionContext spc, IReadOnlyList<ModuleScanner.Module> modules,
        IReadOnlyList<CallInfo> calls) {
        var byModule = new Dictionary<ModuleScanner.Module, List<CallInfo>>();
        foreach (var group in calls.GroupBy(static call => call.Name, StringComparer.Ordinal)) {
            var declared = group.GroupBy(static call => call.TypeFqn, StringComparer.Ordinal)
                .Select(static same => same.First())
                .OrderBy(static call => call.TypeFqn, StringComparer.Ordinal)
                .ToList();
            if (declared.Count > 1) {
                foreach (var call in declared)
                    spc.ReportDiagnostic(DiagnosticInfo.Create(InvalidClientCall, call.Location, call.Name,
                        "more than one type declares it: "
                        + string.Join(", ", declared.Select(static other => other.TypeFqn.Replace("global::", string.Empty))))
                        .ToDiagnostic());
                continue;
            }

            if (ModuleScanner.FindBest(declared[0].Namespace, modules) is not { } module) {
                spc.ReportDiagnostic(DiagnosticInfo.Create(InvalidClientCall, declared[0].Location, declared[0].Name,
                    "its namespace is under no [AppModule]; a call is registered with its module, so move it into a module's "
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
            var className = $"{module.Name}ClientCallExtensions";
            var methodName = $"Add{module.Name}ClientCalls";
            var ordered = pair.Value.OrderBy(static call => call.Name, StringComparer.Ordinal).ToList();
            spc.AddSource($"{className}.g.cs",
                SourceText.From(Registration(module.Namespace, className, methodName, ordered), Encoding.UTF8));

            var prefix = module.Namespace.Length > 0 ? $"global::{module.Namespace}." : "global::";
            ModuleDefaultsEmitter.EmitFiller(spc, module.Namespace, module.TypeName,
                ModuleDefaultsEmitter.AddClientCallsMethod, "ClientCalls",
                $"{prefix}{className}.{methodName}(services);");
        }
    }

    private static string Registration(string ns, string className, string methodName, IReadOnlyList<CallInfo> calls) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.ClientCallGenerator");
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
        foreach (var call in calls) {
            sb.AppendLine($"        services.AddSingleton<{Descriptor}>(new {Descriptor}<{call.TypeFqn}, {call.ResultFqn}>");
            sb.AppendLine("        {");
            sb.AppendLine($"            Name = {SourceLiterals.String(call.Name)},");
            sb.AppendLine($"            Timeout = new global::System.TimeSpan({call.TimeoutTicks.ToString(CultureInfo.InvariantCulture)}L),");
            sb.AppendLine("        });");
        }

        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }
}
