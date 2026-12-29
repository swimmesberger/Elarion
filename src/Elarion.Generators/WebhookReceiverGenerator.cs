using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Registers each record with <c>[WebhookReceiver]</c> with its module (spec 0160, FR-001 to FR-004): one <c>WebhookReceiverDescriptor</c> per
/// receiver, and the use of the package that takes the calls. Its handler is the one of a queue, which
/// <see cref="HandlerRegistrationGenerator"/> registers.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class WebhookReceiverGenerator : IIncrementalGenerator {
    internal const string AttributeMetadataName = "Elarion.Abstractions.Webhooks.WebhookReceiverAttribute";
    internal const string QueuePrefix = "webhooks."; // WebhookReceiverAttribute.QueuePrefix

    private const string Webhooks = "global::Elarion.Abstractions.Webhooks";
    private const string BaseName = "Elarion.Abstractions.Webhooks.ReceivedWebhook";
    private const string SchemeName = "Elarion.Abstractions.Webhooks.IWebhookScheme";
    private const int MaxNameLength = 50;

    // The queue of the webhooks an application sends, and the options beside the receivers in the configuration.
    private static readonly string[] ReservedNames = ["deliver", "path", "maxbodybytes"];

    private static readonly DiagnosticDescriptor InvalidName = new(
        "ELWHK010",
        "The name of a webhook receiver cannot be used",
        "Webhook receiver '{0}' cannot have the name '{1}': {2}",
        "Elarion.Abstractions.Webhooks",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidReceiver = new(
        "ELWHK011",
        "Webhook receiver cannot be used",
        "Webhook receiver '{0}' cannot be used: {1}",
        "Elarion.Abstractions.Webhooks",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidScheme = new(
        "ELWHK012",
        "The scheme of a webhook receiver cannot be used",
        "Webhook receiver '{0}' has the scheme '{1}', which cannot check a webhook: {2}",
        "Elarion.Abstractions.Webhooks",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor NotReached = new(
        "ELWHK013",
        "Webhook receiver takes nothing",
        "Webhook receiver '{0}' takes nothing: {1}",
        "Elarion.Abstractions.Webhooks",
        DiagnosticSeverity.Warning,
        true);

    private sealed record ReceiverInfo(
        string Name,
        EquatableArray<string> Aliases,
        string? SchemeFqn,
        string TypeFqn,
        string TypeName,
        string Namespace,
        LocationInfo Location);

    // A declared receiver: a registration model or the diagnostics that rejected it.
    private sealed record ReceiverResult(ReceiverInfo? Receiver, EquatableArray<DiagnosticInfo> Diagnostics);

    private static class TrackingNames {
        public const string Receivers = "WebhookReceivers";
        public const string Handled = "WebhookReceiversHandled";
        public const string Combined = "WebhookReceiversCombined";
    }

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var receivers = context.SyntaxProvider
            .ForAttributeWithMetadataName(AttributeMetadataName, static (node, _) => node is TypeDeclarationSyntax, static (ctx, _) => Read(ctx))
            .Collect()
            .WithTrackingName(TrackingNames.Receivers);

        // The records some handler of this compilation takes, for the receiver that has none.
        var handled = context.SyntaxProvider
            .CreateSyntaxProvider(static (node, _) => node is ClassDeclarationSyntax { BaseList: not null }, static (ctx, _) => HandledBy(ctx))
            .Where(static type => type is not null)
            .Select(static (type, _) => type!)
            .Collect()
            .Select(static (types, _) => new EquatableArray<string>(
                types.Distinct(StringComparer.Ordinal).OrderBy(static type => type, StringComparer.Ordinal).ToImmutableArray()))
            .WithTrackingName(TrackingNames.Handled);

        var combined = receivers.Combine(handled).Combine(ModuleProviders.CollectModules(context)).Combine(ModuleProviders.GenerationEnabled(context))
            .WithTrackingName(TrackingNames.Combined);

        context.RegisterSourceOutput(combined, static (spc, source) => {
            var (((receivers, handled), modules), enabled) = source;
            if (enabled) Emit(spc, receivers, handled, modules);
        });
    }

    /// <summary>
    /// The queue <c>[WebhookReceiver]</c> gives the record: <see langword="null"/> without the attribute, or with a name this generator refuses.
    /// </summary>
    internal static HandlerRegistrationGenerator.QueueDeclaration? QueueOf(INamedTypeSymbol type) {
        if (JournalRegistrationGenerator.AttributeOf(type, AttributeMetadataName) is not { } attribute) return null;

        var (name, aliases) = NamesOf(attribute);
        if (NameProblem(name) is not null || aliases.Any(static alias => NameProblem(alias) is not null)) return null;

        return new HandlerRegistrationGenerator.QueueDeclaration(QueuePrefix + name,
            aliases.Select(static alias => QueuePrefix + alias).ToImmutableArray(), null, false, false, 0, null);
    }

    private static (string Name, ImmutableArray<string> Aliases) NamesOf(AttributeData attribute) {
        var name = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
        var aliases = attribute.NamedArguments.FirstOrDefault(static named => named.Key == "Aliases").Value;
        return (name ?? "", aliases.Kind == TypedConstantKind.Array && !aliases.IsNull
            ? aliases.Values.Select(static alias => alias.Value as string ?? "").ToImmutableArray()
            : ImmutableArray<string>.Empty);
    }

    private static string? NameProblem(string name) {
        if (ReservedNames.Contains(name, StringComparer.Ordinal)) return "it is taken by the framework";

        return name.Length is > 0 and <= MaxNameLength && name[0] is >= 'a' and <= 'z'
                                                       && name.All(static letter => letter is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')
            ? null
            : $"it is a part of the URL, up to {MaxNameLength} lower-case letters, digits and '-', and starts with a letter, like payments";
    }

    private static string? HandledBy(GeneratorSyntaxContext ctx) {
        if (ctx.SemanticModel.GetDeclaredSymbol((ClassDeclarationSyntax)ctx.Node) is not INamedTypeSymbol { IsAbstract: false } type) return null;

        foreach (var contract in type.AllInterfaces) {
            if (contract.OriginalDefinition.MetadataName != "IHandler`2" || contract.ContainingNamespace.ToDisplayString() != "Elarion.Abstractions") continue;

            // One webhook or a batch of them; the handler of the dead ones is none.
            if (HandlerRegistrationGenerator.MessageOf(contract.TypeArguments[0]) is INamedTypeSymbol message
                && JournalRegistrationGenerator.AttributeOf(message, AttributeMetadataName) is not null
                && !contract.TypeArguments[0].ToDisplayString().Contains("DeadMessage<"))
                return message.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }

        return null;
    }

    private static ReceiverResult Read(GeneratorAttributeSyntaxContext ctx) {
        var type = (INamedTypeSymbol)ctx.TargetSymbol;
        var location = ((TypeDeclarationSyntax)ctx.TargetNode).Identifier.GetLocation();
        var display = type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        var problems = ImmutableArray.CreateBuilder<DiagnosticInfo>();

        var (name, aliases) = NamesOf(ctx.Attributes[0]);
        foreach (var one in aliases.Insert(0, name))
            if (NameProblem(one) is { } problem) problems.Add(DiagnosticInfo.Create(InvalidName, location, display, one, problem));

        if (TypeProblem(type) is { } wrong) problems.Add(DiagnosticInfo.Create(InvalidReceiver, location, display, wrong));

        string? schemeFqn = null;
        if (ctx.Attributes[0].NamedArguments.FirstOrDefault(static named => named.Key == "Scheme").Value is { IsNull: false, Value: ITypeSymbol scheme }) {
            schemeFqn = scheme.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (SchemeProblem(scheme) is { } reason)
                problems.Add(DiagnosticInfo.Create(InvalidScheme, location, display, scheme.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), reason));
        }

        return problems.Count > 0
            ? new ReceiverResult(null, problems.ToImmutable())
            : new ReceiverResult(new ReceiverInfo(name, aliases, schemeFqn, type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), display,
                    type.ContainingNamespace is { IsGlobalNamespace: false } containing ? containing.ToDisplayString() : string.Empty,
                    LocationInfo.From(location)),
                ImmutableArray<DiagnosticInfo>.Empty);
    }

    private static string? TypeProblem(INamedTypeSymbol type) {
        var derives = false;
        for (var current = type.BaseType; current is not null; current = current.BaseType) derives |= current.ToDisplayString() == BaseName;
        if (!derives) return "it does not derive from ReceivedWebhook, which has the id, the time and the body";
        if (JournalRegistrationGenerator.AttributeOf(type, HandlerRegistrationGenerator.QueueAttributeMetadataName) is not null)
            return "it has [Queue] too, and a receiver has a queue of its own; remove [Queue]";
        if (type.IsAbstract || type.TypeParameters.Length > 0) return "it is abstract or generic, so the endpoint cannot make one";
        if (!DeviceKindGenerator.IsNameable(type)) return "it is private, protected or file-local; make it public or internal, so the generated registration can name it";
        if (!HasPlainConstructor(type)) return "it has no constructor without parameters, and the endpoint has nothing to give one";

        for (var current = type; current is not null && current.ToDisplayString() != BaseName; current = current.BaseType)
            foreach (var member in current.GetMembers())
                if (member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true })
                    return $"its member {member.Name} is required, and the endpoint has only what ReceivedWebhook has; read it from Body in the handler";
        return null;
    }

    private static string? SchemeProblem(ITypeSymbol scheme) {
        if (scheme is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, IsUnboundGenericType: false } type) return "it is no class that can be created";
        if (!type.AllInterfaces.Any(static contract => contract.ToDisplayString() == SchemeName)) return "it does not implement IWebhookScheme";
        if (!DeviceKindGenerator.IsNameable(type)) return "it is private, protected or file-local; make it public or internal";
        if (!HasPlainConstructor(type)) return "it has no constructor without parameters";

        for (var current = type; current is not null; current = current.BaseType)
            foreach (var member in current.GetMembers())
                if (member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true })
                    return $"its member {member.Name} is required, and nobody sets it";
        return null;
    }

    private static bool HasPlainConstructor(INamedTypeSymbol type) {
        return type.InstanceConstructors.Any(static constructor => constructor.Parameters.Length == 0
                                                                   && constructor.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
                                                                       or Accessibility.ProtectedOrInternal);
    }

    private static void Emit(SourceProductionContext spc, ImmutableArray<ReceiverResult> results, EquatableArray<string> handled,
        IReadOnlyList<ModuleScanner.Module> modules) {
        foreach (var diagnostic in results.SelectMany(static result => result.Diagnostics).Distinct()) spc.ReportDiagnostic(diagnostic.ToDiagnostic());

        var owners = new Dictionary<string, ReceiverInfo>(StringComparer.Ordinal);
        var byModule = new Dictionary<ModuleScanner.Module, List<ReceiverInfo>>();
        foreach (var receiver in results.Select(static result => result.Receiver).OfType<ReceiverInfo>().OrderBy(static info => info.TypeFqn, StringComparer.Ordinal)) {
            var isUnique = true;
            foreach (var name in receiver.Aliases.AsImmutableArray.Insert(0, receiver.Name).Distinct()) {
                if (!owners.TryGetValue(name, out var other)) {
                    owners[name] = receiver;
                    continue;
                }

                isUnique = false;
                spc.ReportDiagnostic(DiagnosticInfo.Create(InvalidName, receiver.Location, receiver.TypeName, name,
                    $"'{other.TypeName}' has it, and a webhook goes to one receiver").ToDiagnostic());
            }

            if (!isUnique) continue;

            if (ModuleScanner.FindBest(receiver.Namespace, modules) is not { } module) {
                spc.ReportDiagnostic(DiagnosticInfo.Create(NotReached, receiver.Location, receiver.TypeName,
                    "it is under no [AppModule] namespace, so it is not registered; move it into a module").ToDiagnostic());
                continue;
            }

            if (!handled.Contains(receiver.TypeFqn))
                spc.ReportDiagnostic(DiagnosticInfo.Create(NotReached, receiver.Location, receiver.TypeName,
                    $"no handler takes it; write a class with IHandler<{receiver.TypeName}>").ToDiagnostic());

            if (!byModule.TryGetValue(module, out var list)) byModule[module] = list = [];
            list.Add(receiver);
        }

        foreach (var pair in byModule.OrderBy(static pair => pair.Key.Name, StringComparer.Ordinal)) {
            var module = pair.Key;
            var className = $"{module.Name}WebhookReceiverExtensions";
            var methodName = $"Add{module.Name}WebhookReceivers";
            var ordered = pair.Value.OrderBy(static info => info.Name, StringComparer.Ordinal).ToList();
            spc.AddSource($"{className}.g.cs", SourceText.From(Registration(module, className, methodName, ordered), Encoding.UTF8));

            var prefix = module.Namespace.Length > 0 ? $"global::{module.Namespace}." : "global::";
            ModuleDefaultsEmitter.EmitFiller(spc, module.Namespace, module.TypeName, ModuleDefaultsEmitter.AddWebhookReceiversMethod, "WebhookReceivers",
                $"{prefix}{className}.{methodName}(services);");
            ModuleDefaultsEmitter.EmitUses(spc, module.Namespace, module.TypeName,
                ModuleDefaultsEmitter.RecordWebhookReceiverUsesMethod, "WebhookReceiverUses",
                ordered.Select(receiver => CapabilityUseEmission.OfModule(
                    "WebhookReceivers", module.Name, CapabilityUseEmission.ClassNameOf(receiver.TypeName))));
        }
    }

    private static string Registration(ModuleScanner.Module module, string className, string methodName, IReadOnlyList<ReceiverInfo> receivers) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.WebhookReceiverGenerator");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine();
        if (module.Namespace.Length > 0) {
            sb.AppendLine($"namespace {module.Namespace};");
            sb.AppendLine();
        }

        sb.AppendLine($"public static class {className}");
        sb.AppendLine("{");
        sb.AppendLine($"    public static {ModuleDefaultsEmitter.ServiceCollectionFqn} {methodName}(this {ModuleDefaultsEmitter.ServiceCollectionFqn} services)");
        sb.AppendLine("    {");
        foreach (var receiver in receivers) {
            sb.AppendLine($"        services.AddSingleton(new {Webhooks}.WebhookReceiverDescriptor");
            sb.AppendLine("        {");
            sb.AppendLine($"            Name = {SourceLiterals.String(receiver.Name)},");
            if (receiver.Aliases.Count > 0)
                sb.AppendLine($"            Aliases = new[] {{ {string.Join(", ", receiver.Aliases.Select(SourceLiterals.String))} }},");
            sb.AppendLine($"            Module = {SourceLiterals.String(module.Name)},");
            sb.AppendLine($"            Type = typeof({receiver.TypeFqn}),");
            if (receiver.SchemeFqn is not null) sb.AppendLine($"            Scheme = new {receiver.SchemeFqn}(),");
            sb.AppendLine("            EnqueueAsync = static async (services, received, ct) =>");
            sb.AppendLine($"                await services.GetRequiredService<global::Elarion.Abstractions.Queues.IQueue<{receiver.TypeFqn}>>().EnqueueAsync(new {receiver.TypeFqn}");
            sb.AppendLine("                {");
            foreach (var member in new[] { "Id", "Type", "SentAt", "ReceivedAt", "Account", "Body" })
                sb.AppendLine($"                    {member} = received.{member},");
            sb.AppendLine("                }, ct).ConfigureAwait(false),");
            sb.AppendLine("        });");
        }

        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }
}
