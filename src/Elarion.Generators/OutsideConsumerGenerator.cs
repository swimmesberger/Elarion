using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Registers the messages with <c>[ConsumedOutside]</c> (ADR-0291, spec 0142, FR-008): per message a
/// <c>QueueHandlerDescriptor</c> without a handler, as content of the message's module, and the module's use of the queues. The
/// message of a handler is <see cref="HandlerRegistrationGenerator"/>'s.
/// </summary>
/// <remarks>What the build cannot register is <c>ELQUE006</c>; what is wrong with its <c>[Queue]</c> keeps the ids it has.</remarks>
[Generator(LanguageNames.CSharp)]
public sealed class OutsideConsumerGenerator : IIncrementalGenerator {
    internal const string AttributeMetadataName = "Elarion.Abstractions.Queues.ConsumedOutsideAttribute";
    private const string Queues = "global::Elarion.Abstractions.Queues";

    internal static readonly DiagnosticDescriptor InvalidOutside = new(
        "ELQUE006",
        "[ConsumedOutside] cannot be used",
        "The message '{0}' declares [ConsumedOutside], but {1}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private sealed record OutsideInfo(HandlerRegistrationGenerator.QueueDeclaration Queue, int MaxAttempts, bool RunsAgainWhenLost, string TypeFqn,
        string TypeName, string Namespace, LocationInfo Location);

    private sealed record OutsideResult(OutsideInfo? Consumer, EquatableArray<DiagnosticInfo> Problems);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var consumers = context.SyntaxProvider
            .ForAttributeWithMetadataName(AttributeMetadataName, static (node, _) => node is TypeDeclarationSyntax, static (ctx, _) => Read(ctx))
            .Collect().WithTrackingName("OutsideConsumers");
        var combined = consumers.Combine(ModuleProviders.CollectModules(context)).Combine(ModuleProviders.GenerationEnabled(context))
            .WithTrackingName("OutsideConsumersCombined");
        context.RegisterSourceOutput(combined, static (spc, source) => {
            var ((consumers, modules), enabled) = source;
            if (enabled) Emit(spc, consumers, modules);
        });
    }

    private static OutsideResult Read(GeneratorAttributeSyntaxContext ctx) {
        var type = (INamedTypeSymbol)ctx.TargetSymbol;
        var location = ((TypeDeclarationSyntax)ctx.TargetNode).Identifier.GetLocation();
        var display = type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        var problems = new List<DiagnosticInfo>();
        HandlerRegistrationGenerator.QueueDeclaration? queue = null;
        if (JournalRegistrationGenerator.AttributeOf(type, HandlerRegistrationGenerator.QueueAttributeMetadataName) is { } attribute)
            queue = HandlerRegistrationGenerator.ReadQueue(type, attribute, location, problems);
        else Refuse("it is no message of a queue; mark it with [Queue(\"name\")] too");

        if (type.IsAbstract) Refuse("it is abstract, so no message could be read again; mark a type that can be created");
        for (var current = type; current is not null; current = current.ContainingType)
            if (current.TypeParameters.Length > 0) Refuse("it is generic, and its messages are stored under one name");
            else if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
                Refuse("the generated registration cannot see it; make it internal or public");

        var maxAttempts = HandlerRegistrationGenerator.DefaultMaxAttempts;
        var again = true;
        foreach (var named in ctx.Attributes[0].NamedArguments)
            switch (named.Key) {
                case "MaxAttempts" when named.Value.Value is int value:
                    maxAttempts = value;
                    if (value < 1) Refuse("MaxAttempts is not above zero");
                    break;
                case "RunsAgainWhenLost":
                    again = named.Value.Value is true;
                    break;
            }

        return problems.Count == 0 && queue is not null
            ? new OutsideResult(new OutsideInfo(queue, maxAttempts, again, type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), display,
                type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty, LocationInfo.From(location)),
                ImmutableArray<DiagnosticInfo>.Empty)
            : new OutsideResult(null, problems.ToImmutableArray());

        void Refuse(string problem) {
            problems.Add(DiagnosticInfo.Create(InvalidOutside, location, display, problem));
        }
    }

    private static void Emit(SourceProductionContext spc, ImmutableArray<OutsideResult> results, IReadOnlyList<ModuleScanner.Module> modules) {
        foreach (var result in results)
        foreach (var problem in result.Problems)
            spc.ReportDiagnostic(problem.ToDiagnostic());

        var names = new Dictionary<string, OutsideInfo>(StringComparer.Ordinal);
        var byModule = new Dictionary<ModuleScanner.Module, List<OutsideInfo>>();
        foreach (var consumer in results.Select(static result => result.Consumer).OfType<OutsideInfo>()
                     .OrderBy(static consumer => consumer.TypeFqn, StringComparer.Ordinal)) {
            var taken = false;
            foreach (var name in consumer.Queue.Aliases.AsImmutableArray.Insert(0, consumer.Queue.Name).Distinct())
                if (names.TryGetValue(name, out var other)) {
                    taken = true;
                    Refuse(consumer, $"the messages of '{other.TypeName}' are stored under '{name}' too; give each type names of its own");
                }
                else names.Add(name, consumer);

            if (taken) continue;

            if (ModuleScanner.FindBest(consumer.Namespace, modules) is not { } module) {
                Refuse(consumer, "its namespace is under no [AppModule]; it is registered with its module, so move it into a module's namespace");
                continue;
            }

            if (!byModule.TryGetValue(module, out var list)) byModule[module] = list = [];
            list.Add(consumer);
        }

        foreach (var pair in byModule.OrderBy(static pair => pair.Key.Name, StringComparer.Ordinal)) {
            var module = pair.Key;
            var className = $"{module.Name}OutsideConsumerExtensions";
            var methodName = $"Add{module.Name}OutsideConsumers";
            spc.AddSource($"{className}.g.cs", SourceText.From(Registration(module, className, methodName, pair.Value), Encoding.UTF8));
            var prefix = module.Namespace.Length > 0 ? $"global::{module.Namespace}." : "global::";
            ModuleDefaultsEmitter.EmitFiller(spc, module.Namespace, module.TypeName, ModuleDefaultsEmitter.AddOutsideConsumersMethod, "OutsideConsumers",
                $"{prefix}{className}.{methodName}(services);");
        }

        void Refuse(OutsideInfo consumer, string problem) {
            spc.ReportDiagnostic(DiagnosticInfo.Create(InvalidOutside, consumer.Location, consumer.TypeName, problem).ToDiagnostic());
        }
    }

    private static string Registration(ModuleScanner.Module module, string className, string methodName, List<OutsideInfo> consumers) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.OutsideConsumerGenerator");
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
        foreach (var consumer in consumers) {
            AppendDescriptor(sb, consumer);
            sb.AppendLine(
                "        services.AddSingleton(new global::Elarion.Abstractions.Hosting.ElarionCapabilityUse { "
                + "Capability = global::Elarion.Abstractions.Hosting.ElarionCapability.Queues, "
                + $"Module = {SourceLiterals.String(module.Name)}, Handler = {SourceLiterals.String(consumer.TypeName)} }});");
        }

        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void AppendDescriptor(StringBuilder sb, OutsideInfo consumer) {
        const string json = "global::System.Text.Json";
        var queue = consumer.Queue;
        var typeInfo = $"({json}.Serialization.Metadata.JsonTypeInfo<{consumer.TypeFqn}>)options.GetTypeInfo(typeof({consumer.TypeFqn}))";
        sb.AppendLine($"        services.AddSingleton(new {Queues}.QueueHandlerDescriptor");
        sb.AppendLine("        {");
        sb.AppendLine($"            Name = {SourceLiterals.String(queue.Name)},");
        if (queue.Aliases.Count > 0)
            sb.AppendLine($"            Aliases = new[] {{ {string.Join(", ", queue.Aliases.Select(SourceLiterals.String))} }},");
        sb.AppendLine("            Outside = true,");
        sb.AppendLine($"            MaxAttempts = {consumer.MaxAttempts.ToString(CultureInfo.InvariantCulture)},");
        if (!consumer.RunsAgainWhenLost) sb.AppendLine("            RunsAgainWhenLost = false,");
        HandlerRegistrationGenerator.AppendQueueRules(sb, "            ",
            queue.KeyExpression is null ? null : $"static message => {{ var request = ({consumer.TypeFqn})message; return {queue.KeyExpression}; }}",
            queue.InOrder, queue.ContinueAfterFailure, queue.OneWaitingValue, queue.ExpiresTicks);
        sb.AppendLine($"            MessageType = typeof({consumer.TypeFqn}),");
        sb.AppendLine($"            Serialize = static (message, options) => {json}.JsonSerializer.Serialize(({consumer.TypeFqn})message, {typeInfo}),");
        sb.AppendLine($"            Deserialize = static (stored, options) => {json}.JsonSerializer.Deserialize(stored, {typeInfo})");
        sb.AppendLine($"                ?? throw new {json}.JsonException({SourceLiterals.String($"A stored message of the queue '{queue.Name}' is null.")}),");
        sb.AppendLine("        });");
    }
}
