using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// The host's pipeline contributor (ADR-0146): the host-wide decorators of the host's assembly, constructed by
/// generated code for any request and response type, so the pipeline of a handler in a referenced assembly can ask
/// for them at each slot. Emitted into the bootstrapper and registered by its <c>AddElarion</c>.
/// </summary>
internal static class HostPipelineEmission {
    private const string ContributorClassName = "ElarionHandlerPipelineContributor";
    private const string AbstractionsPipeline = "global::Elarion.Abstractions.Pipeline";

    /// <summary>One host-wide decorator, reduced to what the contributor's source needs.</summary>
    /// <param name="TypeFqn">The decorator's fully qualified name without type arguments.</param>
    /// <param name="OpenGenericFqn">The open generic form for <c>typeof</c>.</param>
    /// <param name="TypeParameters">The decorator's own two type parameter names, which its dependencies use.</param>
    /// <param name="Dependencies">The constructor dependencies besides the inner handler.</param>
    /// <param name="HasAppliesTo">Whether the decorator declares the attachment predicate.</param>
    /// <param name="Slot">The <c>PipelineSlot</c> value.</param>
    public sealed record HostDecorator(
        string TypeFqn,
        string OpenGenericFqn,
        EquatableArray<string> TypeParameters,
        EquatableArray<HandlerRegistrationGenerator.DecoratorDependency> Dependencies,
        bool HasAppliesTo,
        int Slot);

    /// <summary>The host-wide decorators, outermost first, and the errors they declare for every operation.</summary>
    public sealed record Model(
        EquatableArray<HostDecorator> Decorators,
        EquatableArray<ErrorContractDiscovery.ErrorDeclaration> Errors) {
        public bool IsEmpty => Decorators.IsEmpty;
    }

    /// <summary>Re-resolves the valid host-wide decorators from the current compilation.</summary>
    public static Model Build(
        EquatableArray<HandlerDecoratorDiscovery.Declaration> declarations,
        Compilation compilation,
        CancellationToken ct) {
        var decorators = ImmutableArray.CreateBuilder<HostDecorator>();
        var errors = new Dictionary<string, ErrorContractDiscovery.ErrorDeclaration>(StringComparer.Ordinal);
        var fmt = SymbolDisplayFormat.FullyQualifiedFormat;
        var hostWide = declarations
            .Where(static d => d.HostWide && d.Kind == HandlerDecoratorDiscovery.DecoratorKind.Handler
                                          && !d.HasConstraints)
            .ToList();
        hostWide.Sort(HandlerDecoratorDiscovery.CompareWithinSlot);
        foreach (var declaration in hostWide) {
            ct.ThrowIfCancellationRequested();
            if (HandlerDecoratorDiscovery.Resolve(compilation, declaration) is not { } definition)
                continue;

            var predicate = DecoratorPredicate.Detect(definition, compilation, out _);
            if (predicate is DecoratorPredicate.Result.NotPublic or DecoratorPredicate.Result.UnsupportedSignature)
                continue;

            var display = definition.ToDisplayString(fmt);
            var typeFqn = display.Substring(0, display.IndexOf('<'));
            decorators.Add(new HostDecorator(
                typeFqn,
                typeFqn + "<,>",
                definition.TypeParameters.Select(static p => p.Name).ToEquatableArray(),
                HandlerRegistrationGenerator.GetDecoratorExtraDependencies(definition, fmt),
                predicate == DecoratorPredicate.Result.Conditional,
                declaration.Slot));

            var owner = definition.ToDisplayString();
            for (var current = definition; current is not null && current.SpecialType != SpecialType.System_Object;
                 current = current.BaseType)
                ErrorContractDiscovery.ReadDeclarations(current.GetAttributes(), owner, _ => null, errors, null);
        }

        return new Model(decorators.ToImmutable(), ErrorContractDiscovery.Sorted(errors.Values));
    }

    /// <summary>
    /// Adds the host-wide decorators' declared errors to an operation of a referenced assembly, whose manifest could not
    /// know its host; the operation's own declaration of a code wins.
    /// </summary>
    public static RpcMethodEmission.Model WithErrors(RpcMethodEmission.Model model, Model host) {
        if (host.Errors.IsEmpty)
            return model;

        var byCode = new Dictionary<string, ErrorContractDiscovery.ErrorDeclaration>(StringComparer.Ordinal);
        foreach (var declaration in model.Errors)
            byCode[declaration.Code] = declaration;

        var added = false;
        foreach (var declaration in host.Errors)
            if (!byCode.ContainsKey(declaration.Code)) {
                byCode[declaration.Code] = declaration;
                added = true;
            }

        return added ? model with { Errors = ErrorContractDiscovery.Sorted(byCode.Values) } : model;
    }

    /// <summary>The registration line of <c>AddElarion</c>.</summary>
    public static void AppendRegistration(StringBuilder sb, Model host, string tryAddExtensions) {
        if (host.IsEmpty)
            return;

        // One instance per process, so the handlers' kept contributions stay valid across the containers a test builds.
        sb.AppendLine(
            $"        {tryAddExtensions}.TryAddSingleton<{AbstractionsPipeline}.IHandlerPipelineContributor>(services, {ContributorClassName}.Instance);");
    }

    /// <summary>The contributor class, nested in the bootstrapper.</summary>
    public static void AppendContributor(StringBuilder sb, Model host) {
        if (host.IsEmpty)
            return;

        const string handlerIface = "global::Elarion.Abstractions.IHandler";
        var decorators = host.Decorators;
        sb.AppendLine(
            "    /// <summary>The host-wide decorators of this host, for the pipelines of handlers in referenced assemblies (ADR-0146).</summary>");
        sb.AppendLine(
            $"    private sealed class {ContributorClassName} : {AbstractionsPipeline}.IHandlerPipelineContributor");
        sb.AppendLine("    {");
        sb.AppendLine($"        public static readonly {ContributorClassName} Instance = new();");
        sb.AppendLine();
        sb.AppendLine(
            $"        public {AbstractionsPipeline}.IHandlerPipelineContribution<TRequest, TResponse>? Contribute<TRequest, TResponse>({AbstractionsPipeline}.HandlerMetadata handler)");
        sb.AppendLine("        {");
        var flags = new List<string>();
        for (var i = 0; i < decorators.Length; i++) {
            var flag = decorators[i].HasAppliesTo
                ? $"{decorators[i].TypeFqn}<TRequest, TResponse>.AppliesTo(handler)"
                : "true";
            sb.AppendLine($"            var __applies{i} = {flag};");
            flags.Add($"__applies{i}");
        }

        sb.AppendLine($"            if (!({string.Join(" || ", flags)})) return null;");
        sb.AppendLine($"            return new Contribution<TRequest, TResponse>(handler, {string.Join(", ", flags)});");
        sb.AppendLine("        }");
        sb.AppendLine();

        var parameters = string.Join(", ", Enumerable.Range(0, decorators.Length).Select(static i => $"bool applies{i}"));
        sb.AppendLine(
            $"        private sealed class Contribution<TRequest, TResponse>({AbstractionsPipeline}.HandlerMetadata metadata, {parameters})");
        sb.AppendLine($"            : {AbstractionsPipeline}.IHandlerPipelineContribution<TRequest, TResponse>");
        sb.AppendLine("        {");
        sb.AppendLine(
            $"            public {handlerIface}<TRequest, TResponse> Decorate({AbstractionsPipeline}.PipelineSlot slot, {handlerIface}<TRequest, TResponse> handler, global::System.IServiceProvider services, global::System.Collections.Generic.ICollection<{AbstractionsPipeline}.PipelineStep>? steps)");
        sb.AppendLine("            {");
        sb.AppendLine("                switch (slot)");
        sb.AppendLine("                {");
        foreach (var (slot, name) in new[] {
                     (HandlerDecoratorDiscovery.SlotOuter, "Outer"),
                     (HandlerDecoratorDiscovery.SlotAdmitted, "Admitted"),
                     (HandlerDecoratorDiscovery.SlotInner, "Inner")
                 }) {
            if (!decorators.Any(d => d.Slot == slot))
                continue;

            sb.AppendLine($"                    case {AbstractionsPipeline}.PipelineSlot.{name}:");
            // Innermost first: the decorators are ordered outermost first.
            for (var i = decorators.Length - 1; i >= 0; i--) {
                if (decorators[i].Slot != slot)
                    continue;

                sb.AppendLine($"                        if (applies{i})");
                sb.AppendLine("                        {");
                sb.AppendLine(
                    $"                            handler = Create{i}<TRequest, TResponse>(handler, services, metadata);");
                sb.AppendLine(
                    $"                            steps?.Add(new {AbstractionsPipeline}.PipelineStep(typeof({decorators[i].OpenGenericFqn}), true));");
                sb.AppendLine("                        }");
            }

            sb.AppendLine("                        break;");
        }

        sb.AppendLine("                }");
        sb.AppendLine();
        sb.AppendLine("                return handler;");
        sb.AppendLine("            }");
        sb.AppendLine("        }");

        // One factory per decorator, generic over the decorator's own type parameter names, so its dependencies (an
        // ILogger<LoggingDecorator<TRequest, TResponse>>) are written as its constructor declares them.
        const string resolve = "global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions";
        for (var i = 0; i < decorators.Length; i++) {
            var decorator = decorators[i];
            var t0 = decorator.TypeParameters[0];
            var t1 = decorator.TypeParameters[1];
            sb.AppendLine();
            sb.AppendLine(
                $"        private static {handlerIface}<{t0}, {t1}> Create{i}<{t0}, {t1}>({handlerIface}<{t0}, {t1}> inner, global::System.IServiceProvider services, {AbstractionsPipeline}.HandlerMetadata metadata)");
            sb.Append($"            => new {decorator.TypeFqn}<{t0}, {t1}>(inner");
            foreach (var dependency in decorator.Dependencies)
                sb.Append(dependency.IsHandlerMetadata
                    ? ", metadata"
                    : dependency.IsOptional
                        ? $", {resolve}.GetService<{dependency.Fqn}>(services)"
                        : $", {resolve}.GetRequiredService<{dependency.Fqn}>(services)");
            sb.AppendLine(");");
        }

        sb.AppendLine("    }");
        sb.AppendLine();
    }
}
