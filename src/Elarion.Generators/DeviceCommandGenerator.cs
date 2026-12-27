using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Registers the records with <c>[DeviceCommand]</c> (spec 0121, FR-010): one <c>DeviceCommandDescriptor</c> per command, as
/// content of its module. A declaration that cannot be used is <c>ELDEV002</c>; two assemblies that declare one name for one
/// kind are refused at the host's start.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class DeviceCommandGenerator : IIncrementalGenerator {
    internal const string DeviceCommandAttributeMetadataName = "Elarion.Devices.DeviceCommandAttribute";

    private const string Descriptor = "global::Elarion.Devices.DeviceCommandDescriptor";

    private static readonly TimeSpan Shortest = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Longest = TimeSpan.FromDays(30);
    private static readonly TimeSpan DefaultExpiry = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DefaultRun = TimeSpan.FromMinutes(10);

    private static readonly DiagnosticDescriptor InvalidDeviceCommand = new(
        "ELDEV002",
        "[DeviceCommand] cannot be used",
        "Device command '{0}' cannot be used: {1}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private sealed record CommandInfo(
        string Name,
        string Kind,
        string Namespace,
        string TypeFqn,
        long ExpiresTicks,
        long RunsForTicks,
        bool Replace,
        LocationInfo Location);

    // A discovered record: a registration model or the diagnostics that rejected it.
    private sealed record CommandResult(CommandInfo? Command, EquatableArray<DiagnosticInfo> Diagnostics);

    private static class TrackingNames {
        public const string Commands = "DeviceCommands";
        public const string Combined = "DeviceCommandsCombined";
    }

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var results = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                DeviceCommandAttributeMetadataName,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => CreateResult(ctx))
            .Where(static result => result is not null)
            .Select(static (result, _) => result!)
            .Collect()
            .WithTrackingName(TrackingNames.Commands);

        var modules = ModuleProviders.CollectModules(context);
        var enabled = ModuleProviders.GenerationEnabled(context);
        var combined = results.Combine(modules).Combine(enabled).WithTrackingName(TrackingNames.Combined);

        context.RegisterSourceOutput(combined, static (spc, source) => {
            var ((results, modules), enabled) = source;
            if (!enabled) return;

            var commands = new List<CommandInfo>();
            foreach (var result in results) {
                foreach (var diagnostic in result.Diagnostics)
                    spc.ReportDiagnostic(diagnostic.ToDiagnostic());

                if (result.Command is not null) commands.Add(result.Command);
            }

            Emit(spc, modules, commands);
        });
    }

    private static CommandResult? CreateResult(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type || ctx.Attributes.Length == 0) return null;

        var attribute = ctx.Attributes[0];
        var name = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
        string? expires = null, runsFor = null;
        var replace = false;
        foreach (var named in attribute.NamedArguments)
            switch (named.Key) {
                case "Expires": expires = named.Value.Value as string; break;
                case "RunsFor": runsFor = named.Value.Value as string; break;
                case "Replace": replace = named.Value.Value is true; break;
            }

        var location = (ctx.TargetNode as TypeDeclarationSyntax)?.Identifier.GetLocation();
        var contracts = type.AllInterfaces.Where(static contract => IsCommandInterface(contract, 1)).ToList();
        var kind = contracts.Count == 1 ? KindOf(contracts[0].TypeArguments[0]) : null;
        var expiry = expires is null ? DefaultExpiry : HandlerRegistrationGenerator.ParseDuration(expires.Trim());
        var run = runsFor is null ? DefaultRun : HandlerRegistrationGenerator.ParseDuration(runsFor.Trim());
        var problem = NameProblem(name) ?? TypeProblem(type, contracts, kind)
            ?? DurationProblem("Expires", expires, expiry) ?? DurationProblem("RunsFor", runsFor, run);
        if (problem is not null)
            return new CommandResult(null,
                ImmutableArray.Create(DiagnosticInfo.Create(InvalidDeviceCommand, location, name ?? type.Name, problem)));

        return new CommandResult(new CommandInfo(
            name!,
            kind!,
            type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty,
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            expiry!.Value.Ticks,
            run!.Value.Ticks,
            replace,
            LocationInfo.From(location)), EquatableArray<DiagnosticInfo>.Empty);
    }

    internal static bool IsCommandInterface(INamedTypeSymbol contract, int arity) {
        return contract is { Name: "IDeviceCommand", ContainingType: null } && contract.Arity == arity
               && contract.ContainingNamespace.ToDisplayString() == "Elarion.Devices";
    }

    // The name a [DeviceKind] class declares, in this assembly or another.
    private static string? KindOf(ITypeSymbol type) {
        foreach (var attribute in type.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == DeviceKindGenerator.DeviceKindAttributeMetadataName
                && attribute.ConstructorArguments.Length > 0)
                return attribute.ConstructorArguments[0].Value as string;
        return null;
    }

    private static string? NameProblem(string? name) {
        return DeviceKindGenerator.IsName(name)
            ? null
            : "a name is 1 to 64 lowercase letters, digits, '-' and '.', starting with a letter";
    }

    private static string? TypeProblem(INamedTypeSymbol type, IReadOnlyList<INamedTypeSymbol> contracts, string? kind) {
        if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.TypeParameters.Length > 0)
            return "it is not on a record or class that can be created and has no type parameters";
        if (!DeviceKindGenerator.IsNameable(type))
            return "its class is private or protected; make it public or internal, so the generated registration can name it";
        return contracts.Count switch {
            0 => "it does not implement IDeviceCommand<TKind> or IDeviceCommand<TKind, TResult>, which says the kind it is for",
            1 => kind is null
                ? $"{contracts[0].TypeArguments[0].Name} is not marked [DeviceKind], so no device can be of that kind"
                : null,
            _ => "it implements IDeviceCommand<TKind> for more than one kind; declare a command for each"
        };
    }

    private static string? DurationProblem(string property, string? text, TimeSpan? value) {
        if (text is null) return null;
        if (value is not { } duration)
            return $"{property} '{text}' cannot be read; use a time span (\"00:05:00\") or a number with s, m, h or d (\"5m\")";

        return duration < Shortest || duration > Longest
            ? $"{property} '{text}' is not between five seconds and 30 days"
            : null;
    }

    private static void Emit(SourceProductionContext spc, IReadOnlyList<ModuleScanner.Module> modules,
        IReadOnlyList<CommandInfo> commands) {
        var byModule = new Dictionary<ModuleScanner.Module, List<CommandInfo>>();
        foreach (var group in commands.GroupBy(static command => (command.Kind, command.Name))) {
            var declared = group.GroupBy(static command => command.TypeFqn, StringComparer.Ordinal)
                .Select(static same => same.First())
                .OrderBy(static command => command.TypeFqn, StringComparer.Ordinal)
                .ToList();
            if (declared.Count > 1) {
                foreach (var command in declared)
                    spc.ReportDiagnostic(DiagnosticInfo.Create(InvalidDeviceCommand, command.Location, command.Name,
                        $"more than one type declares it for the kind '{command.Kind}': "
                        + string.Join(", ", declared.Select(static other => other.TypeFqn.Replace("global::", string.Empty))))
                        .ToDiagnostic());
                continue;
            }

            if (ModuleScanner.FindBest(declared[0].Namespace, modules) is not { } module) {
                spc.ReportDiagnostic(DiagnosticInfo.Create(InvalidDeviceCommand, declared[0].Location, declared[0].Name,
                    "its namespace is under no [AppModule]; a command is registered with its module, so move it into a module's "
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
            var className = $"{module.Name}DeviceCommandExtensions";
            var methodName = $"Add{module.Name}DeviceCommands";
            var ordered = pair.Value.OrderBy(static command => command.Kind, StringComparer.Ordinal)
                .ThenBy(static command => command.Name, StringComparer.Ordinal).ToList();
            spc.AddSource($"{className}.g.cs",
                SourceText.From(Registration(module.Namespace, className, methodName, ordered), Encoding.UTF8));

            var prefix = module.Namespace.Length > 0 ? $"global::{module.Namespace}." : "global::";
            ModuleDefaultsEmitter.EmitFiller(spc, module.Namespace, module.TypeName,
                ModuleDefaultsEmitter.AddDeviceCommandsMethod, "DeviceCommands",
                $"{prefix}{className}.{methodName}(services);");
        }
    }

    private static string Registration(string ns, string className, string methodName, IReadOnlyList<CommandInfo> commands) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.DeviceCommandGenerator");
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
        foreach (var command in commands) {
            sb.AppendLine($"        services.AddSingleton(new {Descriptor}");
            sb.AppendLine("        {");
            sb.AppendLine($"            Name = {SourceLiterals.String(command.Name)},");
            sb.AppendLine($"            Kind = {SourceLiterals.String(command.Kind)},");
            sb.AppendLine($"            Type = typeof({command.TypeFqn}),");
            sb.AppendLine($"            Expires = new global::System.TimeSpan({command.ExpiresTicks.ToString(CultureInfo.InvariantCulture)}L),");
            sb.AppendLine($"            RunsFor = new global::System.TimeSpan({command.RunsForTicks.ToString(CultureInfo.InvariantCulture)}L),");
            if (command.Replace) sb.AppendLine("            Replace = true,");
            sb.AppendLine("        });");
        }

        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }
}
