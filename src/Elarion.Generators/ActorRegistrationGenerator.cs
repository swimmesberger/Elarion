using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Generates the typed surface over <c>[Actor]</c> classes (<c>Elarion.Actors</c>): a public facade
/// interface mirroring the actor's public async methods, an internal facade implementation whose
/// per-method work items invoke the actor statically (no reflection, AOT-safe), and a per-module
/// <c>Add{Module}Actors</c> registration wired into the module's <c>ConfigureDefaultServices</c>.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ActorRegistrationGenerator : IIncrementalGenerator {
    internal const string ActorAttributeMetadataName = "Elarion.Actors.ActorAttribute";
    private const string ReentrantAttributeDisplayName = "Elarion.Actors.ReentrantAttribute";
    private const string FromServicesAttributeDisplayName = "Elarion.Actors.FromServicesAttribute";
    // What a project with ASP.NET Core may write instead; as a plain parameter it would ask the caller for the service.
    private const string MvcFromServicesAttributeDisplayName = "Microsoft.AspNetCore.Mvc.FromServicesAttribute";
    private const string ConsumeEventAttributeDisplayName = "Elarion.Abstractions.Messaging.ConsumeEventAttribute";
    private const string ActorContextMetadataName = "Elarion.Actors.IActorContext";
    private const string ActorContextGenericMetadataName = "Elarion.Actors.IActorContext`1";
    private const string CancellationTokenMetadataName = "System.Threading.CancellationToken";
    private const string TaskMetadataName = "System.Threading.Tasks.Task";
    private const string TaskGenericMetadataName = "System.Threading.Tasks.Task`1";
    private const string ValueTaskMetadataName = "System.Threading.Tasks.ValueTask";
    private const string ValueTaskGenericMetadataName = "System.Threading.Tasks.ValueTask`1";
    private const string AsyncEnumerableGenericMetadataName = "System.Collections.Generic.IAsyncEnumerable`1";

    // Facade signatures must preserve nullable reference annotations (a method returning
    // Task<Quote?> gets a work item and facade of Quote?, not Quote — the bare format drops the
    // annotation and the emitted `return await actor.Method(...)` then fails CS8603 under
    // warnings-as-errors). Applied to method results and parameters only; ctor/key types are
    // used in positions where the annotation is meaningless.
    private static readonly SymbolDisplayFormat NullableAwareFullyQualifiedFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private const string ActorSingletonKeyFqn = "global::Elarion.Actors.ActorSingletonKey";
    private const string UnitFqn = "global::Elarion.Abstractions.Results.Unit";

    private const string CancellationTokenFqn = "global::System.Threading.CancellationToken";
    private const string TaskFqn = "global::System.Threading.Tasks.Task";
    private const string ValueTaskFqn = "global::System.Threading.Tasks.ValueTask";
    private const string AsyncEnumerableFqn = "global::System.Collections.Generic.IAsyncEnumerable";

    private static readonly DiagnosticDescriptor InvalidActorType = new(
        "ELACT001",
        "Invalid [Actor] type",
        "Type '{0}' is annotated with [Actor] but must be a non-static, non-abstract, non-generic, "
        + "non-nested class for the facade generator to wrap it",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidActorMethod = new(
        "ELACT002",
        "Invalid actor method",
        "Public method '{0}' on [Actor] class '{1}' cannot be exposed through the facade: actor methods "
        + "must be non-generic instance methods returning Task/Task<T>/ValueTask/ValueTask<T>/IAsyncEnumerable<T>, "
        + "without ref/out/in or ref-struct parameters and with at most one CancellationToken parameter",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ActorNotInModule = new(
        "ELACT003",
        "Actor is not in any module",
        "Actor '{0}' is annotated with [Actor] but its namespace is not under any [AppModule]; "
        + "it will not be registered. Move the actor under a module's namespace so it is wired by that module.",
        "Elarion.Generators",
        DiagnosticSeverity.Warning,
        true);

    private static readonly DiagnosticDescriptor AmbiguousActorKey = new(
        "ELACT004",
        "Ambiguous actor key",
        "Actor '{0}' declares conflicting keys: use a single IActorContext<TKey> constructor parameter "
        + "(or one [Actor(KeyType = ...)] matching it) to make the actor keyed",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidActorConstructor = new(
        "ELACT005",
        "Invalid actor constructor",
        "Actor '{0}' must have exactly one public constructor so the generator can emit its activator",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidActorStreamMethod = new(
        "ELACT012",
        "Invalid actor stream method",
        "The stream method '{0}' on actor '{1}' (returning IAsyncEnumerable<T>) must not take a "
        + "CancellationToken. The turn token's lifetime ends with "
        + "the attach turn — using it inside the returned stream would observe a recycled token; "
        + "cancellation flows through the enumerator instead (the facade adds the token parameter).",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ActorConsumesEvent = new(
        "ELACT014",
        "An actor cannot consume an event",
        "'{0}' cannot have [ConsumeEvent], because it belongs to an [Actor]: a delivery of an event reaches one node, and each node has "
        + "an actor of its own for the key. Consume the event in a handler, an IHandler<TEvent> with [ConsumeEvent], that keeps what "
        + "follows from it in a row or in a durable object.",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ActorKeepsScopedService = new(
        "ELACT015",
        "An actor cannot keep a scoped service",
        "Actor '{0}' takes '{1}' in its constructor, which belongs to a scope. An actor has one scope for as long as it lives, so it "
        + "would keep the service between its calls, and with it the database connection the service works on. Take it as a "
        + "[FromServices] parameter of the method that uses it, which gives each call a scope of its own, or take IServiceScopeFactory "
        + "and create the scope yourself. Register a service of your own that keeps nothing as a singleton.",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ActorMethodWithoutScope = new(
        "ELACT016",
        "An actor method cannot take a service",
        "Method '{0}' of actor '{1}' cannot take the service '{2}' as a parameter: {3}. Take IServiceScopeFactory in the "
        + "constructor and create the scope where the service is used.",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private enum ReturnShape {
        TaskVoid,
        TaskOfResult,
        ValueTaskVoid,
        ValueTaskOfResult,
        AsyncEnumerable
    }

    // A service the activation's scope resolves, or the actor's context when it is null.
    private sealed record CtorParameterInfo(InjectedService? Service);

    // A service without a key that the constructor takes; IsScoped when the framework's own registration says so. What the
    // application's [Service] classes say is known only where all of them are.
    private sealed record TakenService(string ActorDisplay, string TypeDisplay, string TypeFqn, bool IsScoped, LocationInfo Location);

    // Service is what the scope of the call resolves for the parameter; the facade leaves such a parameter out.
    private sealed record MethodParameterInfo(string Name, string TypeFqn, bool IsCancellationToken, InjectedService? Service);

    private sealed record ActorMethodInfo(
        string Name,
        ReturnShape Return,
        string ResultTypeFqn,
        EquatableArray<MethodParameterInfo> Parameters,
        string WorkItemClassName) {
        /// <summary>The parameters a caller passes, the token included. Computed, because a stored list would be part of the equality.</summary>
        public List<MethodParameterInfo> Visible => [.. Parameters.Where(static parameter => parameter.Service is null)];
    }

    private sealed record ActorInfo(
        string ActorTypeFqn,
        string ActorNamespace,
        string ActorName,
        string FacadeInterfaceName,
        string FacadeImplName,
        string? KeyTypeFqn,
        bool Reentrant,
        int MailboxCapacity,
        bool MailboxFailFast,
        double IdleTimeoutSeconds,
        double CallTimeoutSeconds,
        EquatableArray<CtorParameterInfo> CtorParameters,
        EquatableArray<ActorMethodInfo> Methods,
        string HintName);

    /// <summary>A discovered actor: either an emission model or the diagnostics that rejected it.</summary>
    private sealed record ActorResult(
        ActorInfo? Actor,
        EquatableArray<DiagnosticInfo> Diagnostics,
        EquatableArray<TakenService> Services = default);

    private static class TrackingNames {
        public const string Actors = "Actors";
        public const string Combined = "ActorsCombined";
    }

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var results = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ActorAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax or RecordDeclarationSyntax,
                static (ctx, ct) => CreateActorResult(ctx, ct))
            .Where(static result => result is not null)
            .Select(static (result, _) => result!)
            .Collect()
            .WithTrackingName(TrackingNames.Actors);

        var modules = ModuleProviders.CollectModules(context);
        var trigger = ModuleProviders.GenerationEnabled(context);

        var combined = results.Combine(modules).Combine(ServiceScopeFacts.Collect(context)).Combine(trigger)
            .WithTrackingName(TrackingNames.Combined);

        context.RegisterSourceOutput(combined, static (spc, source) => {
            var (((results, modules), scopeFacts), hasTrigger) = source;
            if (!hasTrigger) return;

            var scopes = ServiceScopeFacts.Map(scopeFacts);
            foreach (var result in results) {
                foreach (var diagnostic in result.Diagnostics)
                    spc.ReportDiagnostic(diagnostic.ToDiagnostic());
                foreach (var service in result.Services)
                    if (service.IsScoped || ServiceLifetimeKnowledge.IsDeclaredShorter(service.TypeFqn, scopes))
                        spc.ReportDiagnostic(DiagnosticInfo.Create(
                            ActorKeepsScopedService, service.Location, service.ActorDisplay, service.TypeDisplay).ToDiagnostic());
            }

            var actors = new List<ActorInfo>();
            foreach (var result in results)
                if (result.Actor is not null)
                    actors.Add(result.Actor);

            actors.Sort(static (left, right) =>
                string.Compare(left.HintName, right.HintName, StringComparison.Ordinal));

            if (actors.Count == 0) return;

            foreach (var actor in actors)
                spc.AddSource($"{actor.HintName}.Actor.g.cs", SourceText.From(GenerateFacade(actor), Encoding.UTF8));

            EmitPerModule(spc, modules, actors);
        });
    }

    private static ActorResult? CreateActorResult(GeneratorAttributeSyntaxContext ctx,
        CancellationToken cancellationToken) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type) return null;

        var location = LocationInfo.From(type);
        var typeDisplay = type.ToDisplayString();

        if (type.IsStatic || type.IsAbstract || type.IsGenericType || type.ContainingType is not null)
            return new ActorResult(null, new[] {
                DiagnosticInfo.Create(InvalidActorType, location, typeDisplay)
            }.ToEquatableArray());

        var compilation = ctx.SemanticModel.Compilation;
        var taskSymbol = compilation.GetTypeByMetadataName(TaskMetadataName);
        var taskGenericSymbol = compilation.GetTypeByMetadataName(TaskGenericMetadataName);
        var valueTaskSymbol = compilation.GetTypeByMetadataName(ValueTaskMetadataName);
        var valueTaskGenericSymbol = compilation.GetTypeByMetadataName(ValueTaskGenericMetadataName);
        var asyncEnumerableSymbol = compilation.GetTypeByMetadataName(AsyncEnumerableGenericMetadataName);
        var cancellationTokenSymbol = compilation.GetTypeByMetadataName(CancellationTokenMetadataName);
        var contextSymbol = compilation.GetTypeByMetadataName(ActorContextMetadataName);
        var contextGenericSymbol = compilation.GetTypeByMetadataName(ActorContextGenericMetadataName);

        var diagnostics = new List<DiagnosticInfo>();

        // Attribute knobs.
        string? explicitName = null;
        ITypeSymbol? attributeKeyType = null;
        var mailboxCapacity = 0;
        var mailboxFailFast = false;
        double idleTimeoutSeconds = 0;
        double callTimeoutSeconds = 0;
        foreach (var named in ctx.Attributes[0].NamedArguments)
            switch (named.Key) {
                case "Name":
                    explicitName = named.Value.Value as string;
                    break;
                case "KeyType":
                    attributeKeyType = named.Value.Value as ITypeSymbol;
                    break;
                case "MailboxCapacity":
                    mailboxCapacity = named.Value.Value is int capacity ? capacity : 0;
                    break;
                case "MailboxFullMode":
                    mailboxFailFast = named.Value.Value is int mode && mode == 1;
                    break;
                case "IdleTimeoutSeconds":
                    idleTimeoutSeconds = named.Value.Value is double idle ? idle : 0;
                    break;
                case "CallTimeoutSeconds":
                    callTimeoutSeconds = named.Value.Value is double call ? call : 0;
                    break;
            }

        var reentrant = false;
        foreach (var attribute in type.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == ReentrantAttributeDisplayName)
                reentrant = true;

        // Constructor: exactly one public constructor carries the activation dependencies.
        var constructors = type.InstanceConstructors
            .Where(static ctor => ctor.DeclaredAccessibility == Accessibility.Public)
            .ToList();
        if (constructors.Count != 1)
            return new ActorResult(null, new[] {
                DiagnosticInfo.Create(InvalidActorConstructor, location, typeDisplay)
            }.ToEquatableArray());

        ITypeSymbol? contextKeyType = null;
        var ambiguousKey = false;
        var ctorParameters = new List<CtorParameterInfo>();
        var services = new List<TakenService>();
        foreach (var parameter in constructors[0].Parameters)
            if (parameter.Type is INamedTypeSymbol named && contextGenericSymbol is not null &&
                SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, contextGenericSymbol)) {
                var parameterKeyType = named.TypeArguments[0];
                if (contextKeyType is not null &&
                    !SymbolEqualityComparer.Default.Equals(contextKeyType, parameterKeyType))
                    ambiguousKey = true;

                contextKeyType = parameterKeyType;
                ctorParameters.Add(new CtorParameterInfo(null));
            }
            else if (contextSymbol is not null &&
                     SymbolEqualityComparer.Default.Equals(parameter.Type, contextSymbol)) {
                ctorParameters.Add(new CtorParameterInfo(null));
            }
            else {
                ctorParameters.Add(new CtorParameterInfo(InjectedService.From(parameter)));
                // The lifetime behind a key is not visible here. A role lease, which has one, is a singleton.
                if (!InjectedService.IsKeyed(parameter)) {
                    var service = parameter.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
                    services.Add(new TakenService(typeDisplay,
                        service.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                        service.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        IsScoped(service),
                        LocationInfo.From(parameter)));
                }
            }

        if (ambiguousKey ||
            (attributeKeyType is not null && contextKeyType is not null &&
             !SymbolEqualityComparer.Default.Equals(attributeKeyType, contextKeyType)))
            return new ActorResult(null, new[] {
                DiagnosticInfo.Create(AmbiguousActorKey, location, typeDisplay)
            }.ToEquatableArray());

        var keyType = attributeKeyType ?? contextKeyType;
        var actorName = explicitName ?? DeriveActorName(type.Name);

        // The generator of event consumers steps aside for an actor, so this one refuses it (ADR-0309).
        foreach (var candidate in type.GetMembers().OfType<IMethodSymbol>().Prepend<ISymbol>(type))
            if (candidate.GetAttributes().Any(static attribute => attribute.AttributeClass?.ToDisplayString() == ConsumeEventAttributeDisplayName))
                diagnostics.Add(DiagnosticInfo.Create(ActorConsumesEvent, LocationInfo.From(candidate),
                    candidate.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)));

        // Public instance methods become facade methods; lifecycle hooks stay off the facade.
        var methods = new List<ActorMethodInfo>();
        var workItemNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in type.GetMembers()) {
            cancellationToken.ThrowIfCancellationRequested();
            if (member is not IMethodSymbol method ||
                method.MethodKind != MethodKind.Ordinary ||
                method.IsStatic ||
                method.IsOverride ||
                method.IsImplicitlyDeclared)
                continue;

            if (method.Name is "OnActivateAsync" or "OnDeactivateAsync") {
                // IActorLifecycle has defaults, so a hook with another parameter compiles and would never run.
                RefuseServices(method, "the runtime calls it through IActorLifecycle, which has no such parameter");
                continue;
            }

            if (method.DeclaredAccessibility != Accessibility.Public) continue;

            ReturnShape shape;
            var resultTypeFqn = string.Empty;
            if (SymbolEqualityComparer.Default.Equals(method.ReturnType, taskSymbol)) {
                shape = ReturnShape.TaskVoid;
            }
            else if (SymbolEqualityComparer.Default.Equals(method.ReturnType, valueTaskSymbol)) {
                shape = ReturnShape.ValueTaskVoid;
            }
            else if (method.ReturnType is INamedTypeSymbol { IsGenericType: true } generic &&
                     SymbolEqualityComparer.Default.Equals(generic.OriginalDefinition, taskGenericSymbol)) {
                shape = ReturnShape.TaskOfResult;
                resultTypeFqn = generic.TypeArguments[0].ToDisplayString(NullableAwareFullyQualifiedFormat);
            }
            else if (method.ReturnType is INamedTypeSymbol { IsGenericType: true } genericValueTask &&
                     SymbolEqualityComparer.Default.Equals(genericValueTask.OriginalDefinition,
                         valueTaskGenericSymbol)) {
                shape = ReturnShape.ValueTaskOfResult;
                resultTypeFqn = genericValueTask.TypeArguments[0]
                    .ToDisplayString(NullableAwareFullyQualifiedFormat);
            }
            else if (asyncEnumerableSymbol is not null &&
                     method.ReturnType is INamedTypeSymbol { IsGenericType: true } genericStream &&
                     SymbolEqualityComparer.Default.Equals(genericStream.OriginalDefinition, asyncEnumerableSymbol)) {
                shape = ReturnShape.AsyncEnumerable;
                resultTypeFqn = genericStream.TypeArguments[0]
                    .ToDisplayString(NullableAwareFullyQualifiedFormat);
            }
            else {
                diagnostics.Add(DiagnosticInfo.Create(
                    InvalidActorMethod, LocationInfo.From(method), method.Name, typeDisplay));
                continue;
            }

            if (shape == ReturnShape.AsyncEnumerable &&
                RefuseServices(method, "the call ends before the stream is read, and the service's scope would end with it"))
                continue;

            var parameters = new List<MethodParameterInfo>();
            var invalid = method.IsGenericMethod;
            var cancellationTokenCount = 0;
            foreach (var parameter in method.Parameters) {
                if (parameter.RefKind != RefKind.None || parameter.Type.IsRefLikeType) {
                    invalid = true;
                    break;
                }

                var isCancellationToken = cancellationTokenSymbol is not null &&
                                          SymbolEqualityComparer.Default.Equals(parameter.Type,
                                              cancellationTokenSymbol);
                if (isCancellationToken) cancellationTokenCount++;

                parameters.Add(new MethodParameterInfo(
                    parameter.Name,
                    parameter.Type.ToDisplayString(NullableAwareFullyQualifiedFormat),
                    isCancellationToken,
                    !isCancellationToken && IsService(parameter) ? InjectedService.From(parameter) : null));
            }

            if (invalid || cancellationTokenCount > 1) {
                diagnostics.Add(DiagnosticInfo.Create(
                    InvalidActorMethod, LocationInfo.From(method), method.Name, typeDisplay));
                continue;
            }

            // A stream method's turn only attaches the subscription; the turn token (a pooled CTS) must
            // never leak into the returned stream.
            if (shape == ReturnShape.AsyncEnumerable && cancellationTokenCount > 0) {
                diagnostics.Add(DiagnosticInfo.Create(
                    InvalidActorStreamMethod, LocationInfo.From(method), method.Name, typeDisplay));
                continue;
            }

            var workItemName = method.Name + "WorkItem";
            var suffix = 1;
            while (!workItemNames.Add(workItemName)) workItemName = method.Name + "WorkItem" + suffix++;

            methods.Add(new ActorMethodInfo(
                method.Name,
                shape,
                resultTypeFqn,
                parameters.ToEquatableArray(),
                workItemName));
        }

        var actorNamespace = type.ContainingNamespace is { IsGlobalNamespace: false } containing
            ? containing.ToDisplayString()
            : string.Empty;
        var actor = new ActorInfo(
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            actorNamespace,
            actorName,
            "I" + actorName,
            actorName + "ActorFacade",
            keyType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            reentrant,
            mailboxCapacity,
            mailboxFailFast,
            idleTimeoutSeconds,
            callTimeoutSeconds,
            ctorParameters.ToEquatableArray(),
            methods.ToEquatableArray(),
            GetHintName(type));

        return new ActorResult(actor, diagnostics.ToEquatableArray(), services.ToEquatableArray());

        bool RefuseServices(IMethodSymbol method, string reason) {
            var refused = false;
            foreach (var parameter in method.Parameters) {
                if (!IsService(parameter)) continue;

                refused = true;
                diagnostics.Add(DiagnosticInfo.Create(ActorMethodWithoutScope, LocationInfo.From(parameter), method.Name, typeDisplay,
                    parameter.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), reason));
            }

            return refused;
        }
    }

    private static bool IsService(IParameterSymbol parameter) {
        return InjectedService.IsKeyed(parameter) || parameter.GetAttributes().Any(static attribute =>
            attribute.AttributeClass?.ToDisplayString() is FromServicesAttributeDisplayName or MvcFromServicesAttributeDisplayName);
    }

    // The provider an actor gets is its scope's own: what it resolves there lives as long as the actor.
    private static bool IsScoped(ITypeSymbol service) {
        return service.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::System.IServiceProvider"
               || ServiceLifetimeKnowledge.Classify(service, SymbolDisplayFormat.FullyQualifiedFormat, new Dictionary<string, int>())
               == ServiceLifetimeKnowledge.Classification.ScopedOrTransient;
    }

    private static string DeriveActorName(string typeName) {
        return typeName.Length > 5 && typeName.EndsWith("Actor", StringComparison.Ordinal)
            ? typeName.Substring(0, typeName.Length - 5)
            : typeName;
    }

    private static string GetHintName(INamedTypeSymbol type) {
        var display = type.ToDisplayString();
        var sb = new StringBuilder(display.Length);
        foreach (var ch in display) sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');

        return sb.ToString();
    }

    private static void EmitPerModule(
        SourceProductionContext spc,
        IReadOnlyList<ModuleScanner.Module> modules,
        IReadOnlyList<ActorInfo> actors) {
        if (modules.Count == 0) return;

        var byModule = new Dictionary<ModuleScanner.Module, List<ActorInfo>>();
        foreach (var actor in actors) {
            var module = ModuleScanner.FindBest(actor.ActorNamespace, modules);
            if (module is null) {
                spc.ReportDiagnostic(Diagnostic.Create(
                    ActorNotInModule,
                    Location.None,
                    actor.ActorTypeFqn.Replace("global::", string.Empty)));
                continue;
            }

            if (!byModule.TryGetValue(module, out var list)) {
                list = [];
                byModule[module] = list;
            }

            list.Add(actor);
        }

        foreach (var kvp in byModule.OrderBy(static x => x.Key.Name, StringComparer.Ordinal)) {
            var module = kvp.Key;
            var className = $"{module.Name}ActorExtensions";
            var methodName = $"Add{module.Name}Actors";
            var ns = module.Namespace.Length > 0 ? module.Namespace : null;

            var source = GenerateRegistration(ns, className, methodName, kvp.Value);
            spc.AddSource($"{module.Name}ActorExtensions.g.cs", SourceText.From(source, Encoding.UTF8));

            var nsPrefix = module.Namespace.Length > 0 ? $"global::{module.Namespace}." : "global::";
            ModuleDefaultsEmitter.EmitFiller(
                spc,
                module.Namespace,
                module.TypeName,
                ModuleDefaultsEmitter.AddActorsMethod,
                "Actors",
                $"{nsPrefix}{className}.{methodName}(services);");
        }
    }

    private static string GenerateFacade(ActorInfo actor) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.ActorRegistrationGenerator");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();
        if (actor.ActorNamespace.Length > 0) {
            sb.AppendLine($"namespace {actor.ActorNamespace};");
            sb.AppendLine();
        }

        var facadeMarker = actor.KeyTypeFqn is null
            ? "global::Elarion.Actors.IActorFacade"
            : $"global::Elarion.Actors.IActorFacade<{actor.KeyTypeFqn}>";

        sb.AppendLine("/// <summary>");
        sb.AppendLine(
            $"/// Typed facade over the <see cref=\"{DocCref(actor.ActorTypeFqn)}\"/> actor: each call is enqueued");
        sb.AppendLine("/// into the actor's mailbox and executed under its single-threaded guarantee. Resolve via");
        sb.AppendLine("/// <see cref=\"global::Elarion.Actors.IActorSystem\"/>.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine($"public interface {actor.FacadeInterfaceName} : {facadeMarker}");
        sb.AppendLine("{");
        var first = true;
        foreach (var method in actor.Methods) {
            if (!first) sb.AppendLine();

            first = false;
            sb.AppendLine(
                $"    /// <summary>Invokes <c>{Plain(actor.ActorTypeFqn)}.{method.Name}</c> through the actor mailbox.</summary>");
            sb.AppendLine($"    {FacadeReturnType(method)} {method.Name}({FacadeParameterList(method)});");
        }

        sb.AppendLine("}");
        sb.AppendLine();

        sb.AppendLine($"internal sealed class {actor.FacadeImplName} : {actor.FacadeInterfaceName}");
        sb.AppendLine("{");
        sb.AppendLine($"    private readonly global::Elarion.Actors.ActorHandle<{actor.ActorTypeFqn}> _handle;");
        sb.AppendLine();
        sb.AppendLine(
            $"    public {actor.FacadeImplName}(global::Elarion.Actors.ActorHandle<{actor.ActorTypeFqn}> handle)");
        sb.AppendLine("    {");
        sb.AppendLine("        _handle = handle;");
        sb.AppendLine("    }");
        foreach (var method in actor.Methods) {
            sb.AppendLine();
            AppendFacadeMethod(sb, actor, method);
        }

        foreach (var method in actor.Methods) {
            sb.AppendLine();
            AppendWorkItem(sb, actor, method);
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void AppendFacadeMethod(StringBuilder sb, ActorInfo actor, ActorMethodInfo method) {
        var tokenName = FacadeTokenName(method);
        var arguments = string.Join(", ", method.Visible
            .Where(static p => !p.IsCancellationToken)
            .Select(static p => p.Name));

        if (method.Return is ReturnShape.AsyncEnumerable) {
            // The attach turn is deferred until enumeration (once per enumeration); the facade token
            // cancels the queued attach and, linked with the enumerator's token, the stream itself.
            sb.AppendLine($"    public {FacadeReturnType(method)} {method.Name}({FacadeParameterList(method)}) =>");
            sb.AppendLine($"        global::Elarion.Actors.Runtime.ActorStreams.Defer<{method.ResultTypeFqn}>(");
            sb.AppendLine(
                $"            elarionAttachToken => _handle.InvokeAsync({method.WorkItemClassName}.Rent({arguments}), elarionAttachToken),");
            sb.AppendLine($"            {tokenName});");
            return;
        }

        var invoke = $"_handle.InvokeAsync({method.WorkItemClassName}.Rent({arguments}), {tokenName})";
        // Pass-through instead of an async/await wrapper (ADR-0042 roadmap): ValueTask shapes
        // return the handle's ValueTask directly; Task shapes call AsTask(), which on the handle's
        // sync-enqueue fast path returns the underlying completion task allocation-free.
        var body = method.Return is ReturnShape.TaskVoid or ReturnShape.TaskOfResult
            ? $"{invoke}.AsTask()"
            : invoke;
        sb.AppendLine($"    public {FacadeReturnType(method)} {method.Name}({FacadeParameterList(method)}) =>");
        sb.AppendLine($"        {body};");
    }

    private static void AppendWorkItem(StringBuilder sb, ActorInfo actor, ActorMethodInfo method) {
        var resultFqn = method.Return switch {
            ReturnShape.TaskVoid or ReturnShape.ValueTaskVoid => UnitFqn,
            ReturnShape.AsyncEnumerable => $"{AsyncEnumerableFqn}<{method.ResultTypeFqn}>",
            _ => method.ResultTypeFqn
        };
        var dataParameters = method.Visible.Where(static p => !p.IsCancellationToken).ToList();

        var poolFqn = $"global::Elarion.Actors.Runtime.ActorWorkItemPool<{method.WorkItemClassName}>";
        sb.AppendLine(
            $"    private sealed class {method.WorkItemClassName} : global::Elarion.Actors.ActorWorkItem<{actor.ActorTypeFqn}, {resultFqn}>");
        sb.AppendLine("    {");
        // Fields are mutable and the item is pooled: Rent reuses a recycled instance and overwrites
        // the arguments, so a completed call allocates no work item. The caller captures the
        // completion task before enqueue, so recycling never disturbs an in-flight await. The
        // default! initializer satisfies nullable analysis for the parameterless pooled ctor; Rent
        // always assigns before the item is used.
        foreach (var parameter in dataParameters)
            sb.AppendLine($"        private {parameter.TypeFqn} _{parameter.Name} = default!;");

        if (dataParameters.Count > 0) sb.AppendLine();

        var rentParameters = string.Join(", ", dataParameters.Select(static p => $"{p.TypeFqn} {p.Name}"));
        sb.AppendLine($"        public static {method.WorkItemClassName} Rent({rentParameters})");
        sb.AppendLine("        {");
        sb.AppendLine($"            var item = {poolFqn}.Rent(static () => new {method.WorkItemClassName}());");
        foreach (var parameter in dataParameters)
            sb.AppendLine($"            item._{parameter.Name} = {parameter.Name};");

        sb.AppendLine("            return item;");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        protected override void Recycle()");
        sb.AppendLine("        {");
        // Clear the arguments before pooling so a reference-typed argument is not retained by the
        // idle item (value-typed args reset harmlessly).
        foreach (var parameter in dataParameters) sb.AppendLine($"            _{parameter.Name} = default!;");

        sb.AppendLine($"            {poolFqn}.Return(this);");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine($"        public override string MethodName => \"{method.Name}\";");
        sb.AppendLine();
        var invokeArguments = string.Join(", ", method.Parameters
            .Select(static p => p.IsCancellationToken ? "cancellationToken" : p.Service?.Resolve("scope.ServiceProvider") ?? $"_{p.Name}"));
        if (method.Return is ReturnShape.AsyncEnumerable) {
            // The attach turn is synchronous: the method subscribes and returns; the enumeration runs
            // off the mailbox. The turn token is deliberately not passed (ELACT012 forbids the
            // parameter). RetainActivation ties the activation's lifetime to the enumeration (refCount
            // lifetime, ADR-0052): idle passivation never ends a live stream mid-flight.
            sb.AppendLine(
                $"        protected override global::System.Threading.Tasks.ValueTask<{resultFqn}> InvokeAsync({actor.ActorTypeFqn} actor, {CancellationTokenFqn} cancellationToken) =>");
            sb.AppendLine(
                $"            new(global::Elarion.Actors.Runtime.ActorStreams.RetainWhileEnumerating(actor.{method.Name}({invokeArguments}), RetainActivation()));");
            sb.AppendLine("    }");
            return;
        }

        sb.AppendLine(
            $"        protected override async global::System.Threading.Tasks.ValueTask<{resultFqn}> InvokeAsync({actor.ActorTypeFqn} actor, {CancellationTokenFqn} cancellationToken)");
        sb.AppendLine("        {");
        // The scope ends before RunAsync answers the caller, so its connection is back in the pool by then (ADR-0323).
        if (method.Parameters.Any(static p => p.Service is not null)) sb.AppendLine("            await using var scope = CreateScope();");

        if (method.Return is ReturnShape.TaskVoid or ReturnShape.ValueTaskVoid) {
            sb.AppendLine($"            await actor.{method.Name}({invokeArguments}).ConfigureAwait(false);");
            sb.AppendLine($"            return {UnitFqn}.Value;");
        }
        else {
            sb.AppendLine($"            return await actor.{method.Name}({invokeArguments}).ConfigureAwait(false);");
        }

        sb.AppendLine("        }");
        sb.AppendLine("    }");
    }

    private static string GenerateRegistration(
        string? ns,
        string className,
        string methodName,
        IReadOnlyList<ActorInfo> actors) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.ActorRegistrationGenerator");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine();
        if (ns is not null) {
            sb.AppendLine($"namespace {ns};");
            sb.AppendLine();
        }

        sb.AppendLine("/// <summary>Registers this module's [Actor] classes with the Elarion actor system.</summary>");
        sb.AppendLine($"public static class {className}");
        sb.AppendLine("{");
        sb.AppendLine($"    /// <summary>Adds the actor system and this module's actor registrations.</summary>");
        sb.AppendLine(
            $"    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection {methodName}(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
        sb.AppendLine("    {");
        sb.AppendLine(
            "        global::Microsoft.Extensions.DependencyInjection.ActorServiceCollectionExtensions.AddElarionActorSystem(services);");
        foreach (var actor in actors) AppendActorRegistration(sb, actor);

        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void AppendActorRegistration(StringBuilder sb, ActorInfo actor) {
        var keyFqn = actor.KeyTypeFqn ?? ActorSingletonKeyFqn;
        var facadeFqn = actor.ActorNamespace.Length > 0
            ? $"global::{actor.ActorNamespace}.{actor.FacadeInterfaceName}"
            : $"global::{actor.FacadeInterfaceName}";
        var facadeImplFqn = actor.ActorNamespace.Length > 0
            ? $"global::{actor.ActorNamespace}.{actor.FacadeImplName}"
            : $"global::{actor.FacadeImplName}";

        var activatorArguments = string.Join(", ", actor.CtorParameters.Select(static parameter =>
            parameter.Service?.Resolve("serviceProvider") ?? "context"));

        sb.AppendLine();
        sb.AppendLine(
            $"        global::Microsoft.Extensions.DependencyInjection.ActorServiceCollectionExtensions.AddElarionActor(services, new global::Elarion.Actors.ActorRegistration<{actor.ActorTypeFqn}, {keyFqn}, {facadeFqn}>");
        sb.AppendLine("        {");
        sb.AppendLine($"            Name = \"{actor.ActorName}\",");
        sb.AppendLine("            Options = new global::Elarion.Actors.ActorOptions");
        sb.AppendLine("            {");
        sb.AppendLine(
            $"                MailboxCapacity = {(actor.MailboxCapacity > 0 ? actor.MailboxCapacity.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null")},");
        sb.AppendLine(
            $"                MailboxFullMode = global::Elarion.Actors.ActorMailboxFullMode.{(actor.MailboxFailFast ? "Fail" : "Wait")},");
        sb.AppendLine(
            $"                IdleTimeout = {TimeoutExpression(actor.IdleTimeoutSeconds, "DefaultIdleTimeout")},");
        sb.AppendLine(
            $"                CallTimeout = {TimeoutExpression(actor.CallTimeoutSeconds, "DefaultCallTimeout")},");
        sb.AppendLine($"                Reentrant = {(actor.Reentrant ? "true" : "false")}");
        sb.AppendLine("            },");
        sb.AppendLine(
            $"            Activator = static (serviceProvider, context) => new {actor.ActorTypeFqn}({activatorArguments}),");
        sb.AppendLine($"            Facade = static handle => new {facadeImplFqn}(handle)");
        sb.AppendLine("        });");
    }

    private static string TimeoutExpression(double seconds, string defaultProperty) {
        if (seconds < 0) return "null";

        if (seconds == 0) return $"global::Elarion.Actors.ActorOptions.{defaultProperty}";

        return
            $"global::System.TimeSpan.FromSeconds({seconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture)})";
    }

    private static string FacadeReturnType(ActorMethodInfo method) {
        return method.Return switch {
            ReturnShape.TaskVoid => TaskFqn,
            ReturnShape.TaskOfResult => $"{TaskFqn}<{method.ResultTypeFqn}>",
            ReturnShape.ValueTaskVoid => ValueTaskFqn,
            ReturnShape.AsyncEnumerable => $"{AsyncEnumerableFqn}<{method.ResultTypeFqn}>",
            _ => $"{ValueTaskFqn}<{method.ResultTypeFqn}>"
        };
    }

    private static string FacadeTokenName(ActorMethodInfo method) {
        foreach (var parameter in method.Parameters)
            if (parameter.IsCancellationToken)
                return parameter.Name;

        // The facade always exposes a trailing token (it controls queue wait + call timeout) even
        // when the actor method has none; dodge collisions with data parameter names.
        return method.Visible.Any(static p => p.Name == "cancellationToken")
            ? "elarionCancellationToken"
            : "cancellationToken";
    }

    private static string FacadeParameterList(ActorMethodInfo method) {
        var parts = new List<string>();
        var hasToken = false;
        var visible = method.Visible;
        for (var i = 0; i < visible.Count; i++) {
            var parameter = visible[i];
            if (parameter.IsCancellationToken) {
                hasToken = true;
                // `= default` is only legal on a trailing parameter; a mid-list token stays required.
                var suffix = i == visible.Count - 1 ? " = default" : string.Empty;
                parts.Add($"{CancellationTokenFqn} {parameter.Name}{suffix}");
            }
            else {
                parts.Add($"{parameter.TypeFqn} {parameter.Name}");
            }
        }

        if (!hasToken) parts.Add($"{CancellationTokenFqn} {FacadeTokenName(method)} = default");

        return string.Join(", ", parts);
    }

    private static string Plain(string fqn) {
        return fqn.Replace("global::", string.Empty);
    }

    private static string DocCref(string fqn) {
        return Plain(fqn).Replace('<', '{').Replace('>', '}');
    }
}
