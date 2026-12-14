using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// Adds the error declarations an operation inherits from outside its handler class (ADR-0080, ADR-0170):
/// <c>[ProducesError]</c> on the application decorators that wrap it (<c>[HandlerDecorator]</c>, ADR-0146) and the
/// answers of the transaction stage of a command. A module or an assembly declares nothing: a handler's own errors are
/// the cases of its result, and a <c>[ProducesError]</c> on an <c>[AppModule]</c> class is reported (<c>ELRPC022</c>).
/// Those declarations live in other files, so
/// this is a second stage over the discovered operations, combined with the shared module provider, the decorator
/// declarations and the current compilation: each handler is re-resolved by metadata name (a symbol-table lookup, never
/// a tree scan), and its decorators are selected by the same code the handler registration generator uses, so the
/// declared contract and the generated pipeline cannot disagree.
/// </summary>
/// <remarks>
/// A code declared closer to the handler wins: the handler's own declarations and the framework's implied failures
/// (already in <see cref="RpcMethodEmission.Model.Errors"/>), then the decorators in pipeline order (outermost
/// first). A decorator excluded by its generic constraints contributes nothing; an <c>AppliesTo</c> predicate runs at
/// runtime, so a conditional decorator contributes to every operation it can wrap. Invalid or conflicting declarations
/// on a decorator are reported once per pass.
/// </remarks>
internal sealed class ErrorContractScopes {
    private readonly Compilation _compilation;
    private readonly EquatableArray<ModuleScanner.Module> _modules;
    private readonly EquatableArray<HandlerDecoratorDiscovery.Declaration> _decorators;
    private readonly bool _isHost;
    private readonly Dictionary<INamedTypeSymbol, List<ErrorContractDiscovery.ErrorDeclaration>> _decoratorDeclarations =
        new(SymbolEqualityComparer.Default);
    private readonly Action<DiagnosticInfo>? _report;

    private ErrorContractScopes(
        Compilation compilation,
        EquatableArray<ModuleScanner.Module> modules,
        EquatableArray<HandlerDecoratorDiscovery.Declaration> decorators,
        bool isHost,
        Action<DiagnosticInfo>? report,
        CancellationToken ct) {
        _compilation = compilation;
        _modules = modules;
        _decorators = decorators;
        _isHost = isHost;
        _report = report;

        // A module class used to declare errors for every operation in it; nothing reads that any more (ADR-0170).
        if (report is null)
            return;

        foreach (var module in modules) {
            ct.ThrowIfCancellationRequested();
            if (ModuleScanner.ResolveType(compilation, module) is not { } moduleSymbol
                || !SymbolEqualityComparer.Default.Equals(moduleSymbol.ContainingAssembly, compilation.Assembly))
                continue;

            foreach (var attribute in moduleSymbol.GetAttributes())
                if (attribute.AttributeClass?.ToDisplayString() == ErrorContractDiscovery.ProducesErrorAttributeMetadataName)
                    report(DiagnosticInfo.Create(
                        ProducesErrorOnModule,
                        attribute.ApplicationSyntaxReference?.GetSyntax(ct).GetLocation()
                        ?? moduleSymbol.Locations.FirstOrDefault(),
                        moduleSymbol.ToDisplayString()));
        }
    }

    public static readonly DiagnosticDescriptor ProducesErrorOnModule = new(
        "ELRPC022",
        "[ProducesError] on a module is not read",
        "Module '{0}' carries [ProducesError], which declares nothing for its operations: declare a handler's own errors "
        + "as cases of its result (Result<T, TError1, …>), and an error it forwards with [ProducesError] on the handler",
        "Elarion.Operations",
        DiagnosticSeverity.Error,
        true);

    /// <summary>
    /// Returns <paramref name="models"/> with every current-compilation operation's inherited declarations merged
    /// into its contract. <paramref name="report"/> receives the decorator, module and assembly diagnostics; pass
    /// <see langword="null"/> from a generator that does not own them.
    /// </summary>
    public static EquatableArray<RpcMethodEmission.Model> Apply(
        EquatableArray<RpcMethodEmission.Model> models,
        EquatableArray<ModuleScanner.Module> modules,
        EquatableArray<HandlerDecoratorDiscovery.Declaration> decorators,
        bool isHost,
        Compilation compilation,
        Action<DiagnosticInfo>? report,
        CancellationToken ct) {
        // Without the attribute in the compilation's references nothing can be declared anywhere.
        if (compilation.GetTypeByMetadataName(ErrorContractDiscovery.ProducesErrorAttributeMetadataName) is null)
            return models;

        var scopes = new ErrorContractScopes(compilation, modules, decorators, isHost, report, ct);
        var result = new List<RpcMethodEmission.Model>(models.Length);
        foreach (var model in models) {
            ct.ThrowIfCancellationRequested();
            result.Add(scopes.Resolve(model));
        }

        return result.ToEquatableArray();
    }

    private RpcMethodEmission.Model Resolve(RpcMethodEmission.Model model) {
        if (model.HandlerMetadataName is null
            || _compilation.Assembly.GetTypeByMetadataName(model.HandlerMetadataName) is not { } handler)
            return model;

        var inherited = new List<ErrorContractDiscovery.ErrorDeclaration>();
        AddPipelineDeclarations(handler, model.HandlerNamespace, inherited);
        if (inherited.Count == 0)
            return model;

        var byCode = new Dictionary<string, ErrorContractDiscovery.ErrorDeclaration>(StringComparer.Ordinal);
        foreach (var declaration in model.Errors)
            byCode[declaration.Code] = declaration;

        var added = false;
        foreach (var declaration in inherited)
            if (!byCode.ContainsKey(declaration.Code)) {
                byCode[declaration.Code] = declaration;
                added = true;
            }

        return added ? model with { Errors = ErrorContractDiscovery.Sorted(byCode.Values) } : model;
    }

    // The application decorators that wrap the handler, outermost first, filtered by their scope and generic
    // constraints exactly like HandlerRegistrationGenerator.ResolveDecorators; then the transaction stage's answers.
    private void AddPipelineDeclarations(
        INamedTypeSymbol handler, string handlerNamespace, List<ErrorContractDiscovery.ErrorDeclaration> inherited) {
        if (HandlerShape.FindHandlerInterface(handler) is not { } handlerInterface)
            return;

        var requestType = handlerInterface.TypeArguments[0];
        // The decorators wrap the pipeline, which is built over the handler's own result (ADR-0210). Their scopes and
        // AppliesTo predicates are read against Result<T>, the response the transports and the metadata see.
        var responseType = ErrorUnionShape.TransportResponse(handlerInterface.TypeArguments[1], _compilation);
        foreach (var declaration in HandlerDecoratorDiscovery.Candidates(
                     _decorators, HandlerDecoratorDiscovery.DecoratorKind.Handler, handlerNamespace,
                     _modules.AsImmutableArray, _isHost)) {
            if (HandlerDecoratorDiscovery.Resolve(_compilation, declaration) is not { } definition
                || !HandlerRegistrationGenerator.SatisfiesConstraints(definition, requestType, responseType))
                continue;

            inherited.AddRange(DecoratorDeclarations(definition));
        }

        if (OwnsCommandUnitOfWork(handler, requestType))
            inherited.AddRange(ErrorContractDiscovery.ConcurrencyErrors);
    }

    // Mirrors the transaction stage for the operations a schema describes (ADR-0146): a command without [NoTransaction]
    // gets a unit of work, and so the answers to its concurrency failures (ADR-0138). An [Idempotent] command owns its
    // unit of work in the idempotency stage, whose codes ErrorContractDiscovery implies; a query owns none.
    private bool OwnsCommandUnitOfWork(INamedTypeSymbol handler, ITypeSymbol requestType) {
        return HandlerRegistrationGenerator.RequestImplementsMarker(
                   requestType, _compilation, HandlerRegistrationGenerator.CommandMarkerMetadataName)
               && !HandlerRegistrationGenerator.HasNoTransaction(handler);
    }

    private List<ErrorContractDiscovery.ErrorDeclaration> DecoratorDeclarations(INamedTypeSymbol definition) {
        if (_decoratorDeclarations.TryGetValue(definition, out var cached))
            return cached;

        var byCode = new Dictionary<string, ErrorContractDiscovery.ErrorDeclaration>(StringComparer.Ordinal);
        var owner = definition.ToDisplayString();
        var location = definition.Locations.FirstOrDefault(static l => l.IsInSource);
        for (var current = definition; current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType)
            ErrorContractDiscovery.ReadDeclarations(current.GetAttributes(), owner, _ => location, byCode, _report);

        var declarations = byCode.Values.ToList();
        _decoratorDeclarations[definition] = declarations;
        return declarations;
    }

}
