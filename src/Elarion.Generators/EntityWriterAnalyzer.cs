using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Elarion.Generators;

/// <summary>
/// Keeps the writes to a shared-kernel entity in the module its <c>[WrittenBy]</c> names (ADR-0107): a write in another
/// module's code is <c>ELMOD032</c>, one in code under no module <c>ELMOD033</c>, and an attribute that names no writer
/// <c>ELMOD034</c>.
/// </summary>
/// <remarks>
/// <para>
/// Where <see cref="ModuleBoundaryAnalyzer"/> reads the dependency surface of a type, this reads the operations of its
/// code, because reading the entity stays free and only a write is reported: creating a row (<c>new</c>, <c>with</c>),
/// assigning a member, changing a collection a member holds, and handing the entity to the change tracker, a bulk
/// operation or a write of the SQL session. Membership of the writing code is the rule of
/// <see cref="ModuleMembership"/>.
/// </para>
/// <para>
/// Code inside a type that itself names a writer counts as that module's code, so an entity changes itself, and an
/// aggregate its children, through methods of its own. Whoever calls such a method is not seen; nor is SQL text.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class EntityWriterAnalyzer : DiagnosticAnalyzer {
    private const string WrittenByAttributeMetadataName = "Elarion.Abstractions.Modules.WrittenByAttribute";
    private const string EntityFrameworkNamespace = "Microsoft.EntityFrameworkCore";
    private const string ChangeTrackingNamespace = "Microsoft.EntityFrameworkCore.ChangeTracking";

    private static readonly DiagnosticDescriptor WrittenByAnotherModule = new(
        "ELMOD032",
        "A module writes an entity another module owns the writes of",
        "Module '{0}' writes '{1}' ({2}), which only module '{3}' writes; call the [ModuleContract] of module '{3}', or let it react to an event",
        "Elarion.Modules",
        DiagnosticSeverity.Warning,
        true,
        "The entity is shared, so every module reads and joins it, and its [WrittenBy] names the one module that " +
        "creates, changes and deletes its rows. Move the write into that module and call it through a " +
        "[ModuleContract], or publish an event it reacts to. A write that is deliberate is suppressed where it " +
        "stands, with a reason.");

    private static readonly DiagnosticDescriptor WrittenOutsideModules = new(
        "ELMOD033",
        "Code under no module writes an entity a module owns the writes of",
        "Code under no module writes '{0}' ({1}), which only module '{2}' writes; move '{3}' into module '{2}', or the write into a method of the entity",
        "Elarion.Modules",
        DiagnosticSeverity.Warning,
        true,
        "Code in the shared kernel or the host is callable from every module, so a helper there that writes the " +
        "entity lets any module write it. Move it into the module the entity's [WrittenBy] names. Entity Framework " +
        "Core configurations and contexts, whose model code creates seed rows, and test projects are not reported.");

    private static readonly DiagnosticDescriptor NamesNoWriter = new(
        "ELMOD034",
        "[WrittenBy] names no writer",
        "[WrittenBy(\"{0}\")] on '{1}' has no effect: {2}",
        "Elarion.Modules",
        DiagnosticSeverity.Warning,
        true,
        "[WrittenBy] belongs on an entity other modules can reference, one declared under no module or published by " +
        "its module, and names the module by the name its [AppModule] declares.");

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray =
        ImmutableArray.Create(WrittenByAnotherModule, WrittenOutsideModules, NamesNoWriter);

    private static readonly ImmutableHashSet<string> TrackerMethods = ImmutableHashSet.Create(StringComparer.Ordinal,
        "Add", "AddAsync", "AddRange", "AddRangeAsync", "Attach", "AttachRange", "Update", "UpdateRange", "Remove",
        "RemoveRange");

    private static readonly ImmutableHashSet<string> SetMethods = ImmutableHashSet.Create(StringComparer.Ordinal,
        "ExecuteUpdate", "ExecuteUpdateAsync", "ExecuteDelete", "ExecuteDeleteAsync", "ExecuteInsertAsync",
        "ExecuteUpsertAsync", "ExecuteInsertReadBackAsync", "ExecuteUpsertReadBackAsync");

    private static readonly ImmutableHashSet<string> CollectionMethods = ImmutableHashSet.Create(StringComparer.Ordinal,
        "Add", "AddRange", "Insert", "InsertRange", "Remove", "RemoveAt", "RemoveAll", "RemoveRange", "RemoveWhere",
        "Clear");

    private static readonly ImmutableArray<string> SessionWritePrefixes =
        ImmutableArray.Create("Insert", "Update", "Upsert", "Delete", "CopyIn");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start => {
            var compilation = start.Compilation;
            if (compilation.GetTypeByMetadataName(WrittenByAttributeMetadataName) is not { } writtenBy)
                return;

            var options = start.Options.AnalyzerConfigOptionsProvider.GlobalOptions;
            if (ElarionBuildProperties.IsTest(options))
                return; // A test arranges the rows it reads.

            var assemblyModule = ModuleMembership.ReadAssemblyModule(compilation.Assembly);
            var modules = assemblyModule is null ? CollectModules(compilation, start.CancellationToken) : [];
            var state = new EntityWriters(
                writtenBy,
                assemblyModule,
                modules,
                modules.Count > 0 || ElarionBuildProperties.IsBootstrapperHost(options, compilation.Options.OutputKind)
                    ? VisibleModules(compilation, modules)
                    : null,
                compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.DbContext"),
                compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.DbSet`1"),
                compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.IEntityTypeConfiguration`1"),
                compilation.GetTypeByMetadataName("Elarion.Sql.ISqlStatementSession"),
                compilation.GetSpecialType(SpecialType.System_Collections_Generic_ICollection_T));

            start.RegisterSymbolAction(symbol => AnalyzeAttribute(symbol, state), SymbolKind.NamedType);
            start.RegisterOperationAction(operation => AnalyzeCreation(operation, state),
                OperationKind.ObjectCreation, OperationKind.With);
            start.RegisterOperationAction(operation => AnalyzeAssignment(operation, state),
                OperationKind.SimpleAssignment, OperationKind.CompoundAssignment, OperationKind.CoalesceAssignment,
                OperationKind.DeconstructionAssignment, OperationKind.Increment, OperationKind.Decrement);
            start.RegisterOperationAction(operation => AnalyzeInvocation(operation, state), OperationKind.Invocation);
        });
    }

    // ELMOD034. A name no visible module carries is reported only where the modules are visible: in the host, and in an
    // assembly that declares modules. In a kernel assembly of its own the writer lives further up, so a wrong name shows
    // at the writer's first write.
    private static void AnalyzeAttribute(SymbolAnalysisContext context, EntityWriters state) {
        var type = (INamedTypeSymbol)context.Symbol;
        var attribute = type.GetAttributes().FirstOrDefault(a =>
            SymbolEqualityComparer.Default.Equals(a.AttributeClass, state.WrittenBy));
        if (attribute is null)
            return;

        var writer = attribute.ConstructorArguments.FirstOrDefault().Value as string ?? string.Empty;
        var owner = state.OwnerOfLocal(type);
        string? problem = null;
        if (type.IsStatic)
            problem = "a static class holds no rows; put it on the entity";
        else if (owner is not null && !state.IsPublished(type))
            problem = $"the type is internal to module '{owner}', which makes it that module's already; remove the attribute, or move the entity out of the module to share it";
        else if (owner is not null && owner != writer)
            problem = $"module '{owner}' publishes the type, so module '{owner}' writes it; name it, or move the entity out of the module";
        else if (owner is null && state.VisibleModules is { } visible && !visible.Contains(writer))
            problem = visible.Count == 0
                ? "the application has no module of that name"
                : $"the application has no module of that name, only {string.Join(", ", visible.OrderBy(static n => n, StringComparer.Ordinal))}";

        if (problem is not null)
            context.ReportDiagnostic(Diagnostic.Create(NamesNoWriter,
                attribute.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation() ??
                type.Locations.FirstOrDefault() ?? Location.None, writer, type.Name, problem));
    }

    private static void AnalyzeCreation(OperationAnalysisContext context, EntityWriters state) {
        if (state.Written(context.Operation.Type) is { } entity)
            Report(context, state, entity, context.Operation is IWithOperation ? "with" : $"new {entity.Name}");
    }

    private static void AnalyzeAssignment(OperationAnalysisContext context, EntityWriters state) {
        switch (context.Operation) {
            case IDeconstructionAssignmentOperation deconstruction:
                foreach (var target in TupleElements(deconstruction.Target))
                    AnalyzeTarget(context, state, target);
                break;
            case IAssignmentOperation assignment:
                AnalyzeTarget(context, state, assignment.Target);
                break;
            case IIncrementOrDecrementOperation step:
                AnalyzeTarget(context, state, step.Target);
                break;
        }
    }

    private static void AnalyzeTarget(OperationAnalysisContext context, EntityWriters state, IOperation target) {
        if (target is not IMemberReferenceOperation { Instance: { } instance } member)
            return; // A local, a parameter or a static member.

        // The members a new object or a copy is given are part of creating it, which is reported once.
        if (instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver } &&
            context.Operation.Parent?.Parent is IObjectCreationOperation or IWithOperation)
            return;

        if (state.Written(instance.Type) is { } entity) {
            Report(context, state, entity, $"sets {entity.Name}.{member.Member.Name}");
            return;
        }

        // Entry(entity).State, and the property, reference and collection entries of it.
        if (instance.Type is INamedTypeSymbol { TypeArguments.Length: > 0 } entry &&
            IsIn(entry, ChangeTrackingNamespace) && state.Written(entry.TypeArguments[0]) is { } tracked)
            Report(context, state, tracked, $"sets {entry.Name}.{member.Member.Name}");
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, EntityWriters state) {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;

        if (TrackerMethods.Contains(method.Name) &&
            (DerivesFrom(method.ContainingType, state.DbContext) || DerivesFrom(method.ContainingType, state.DbSet))) {
            if (WrittenArgument(invocation, state) is { } tracked)
                Report(context, state, tracked, $"{method.ContainingType.Name}.{method.Name}");
            return;
        }

        if (method.IsExtensionMethod && method.Parameters.Length > 0) {
            var receiver = method.Parameters[0].Type;
            if (SetMethods.Contains(method.Name) &&
                (IsIn(method.ContainingType, EntityFrameworkNamespace) ||
                 IsIn(method.ContainingType, "Elarion.EntityFrameworkCore.BulkOperations"))) {
                if (method.TypeArguments.FirstOrDefault() is { } row && state.Written(row) is { } set)
                    Report(context, state, set, method.Name);
                return;
            }

            if (state.SqlSession is not null && SymbolEqualityComparer.Default.Equals(receiver, state.SqlSession) &&
                SessionWritePrefixes.Any(prefix => method.Name.StartsWith(prefix, StringComparison.Ordinal))) {
                // An insert from a query and a write of the tenant's rows carry no row: their type argument names the
                // record (ADR-0250). The tables a query reads are SQL text, and reading them is allowed.
                if ((WrittenArgument(invocation, state) ??
                     (CreatesInPlace(invocation, state) ? null : state.Written(method.TypeArguments.FirstOrDefault()))) is { } row)
                    Report(context, state, row, $"ISqlSession.{method.Name}");
                return;
            }
        }

        // Entry(entity).CurrentValues.SetValues(…)
        if (method.Name == "SetValues" && IsIn(method.ContainingType, ChangeTrackingNamespace) &&
            invocation.Instance is IPropertyReferenceOperation {
                Instance.Type: INamedTypeSymbol { TypeArguments.Length: > 0 } entry
            } && state.Written(entry.TypeArguments[0]) is { } valued) {
            Report(context, state, valued, "PropertyValues.SetValues");
            return;
        }

        // company.BankAccounts.Add(…): the collection is a member of the entity, so its rows hang off it.
        if (CollectionMethods.Contains(method.Name) &&
            invocation.Instance is IMemberReferenceOperation { Instance: { } holder } collection &&
            state.Written(holder.Type) is { } owner && state.IsCollection(collection.Type))
            Report(context, state, owner, $"{owner.Name}.{collection.Member.Name}.{method.Name}");
    }

    // The entity type among the arguments of a write, by the type each argument has before it is converted to the
    // parameter's: Add(object), AddRange(params object[]), a sequence of entities. An argument that creates its entity in
    // place is reported as the creation, not twice.
    private static INamedTypeSymbol? WrittenArgument(IInvocationOperation invocation, EntityWriters state) {
        foreach (var argument in invocation.Arguments) {
            var value = Unwrap(argument.Value);
            if (value is IArrayCreationOperation { Initializer: { } initializer })
                foreach (var element in initializer.ElementValues) {
                    var item = Unwrap(element);
                    if (item is not IObjectCreationOperation && state.Written(item.Type) is { } inArray)
                        return inArray;
                }
            else if (value is ICollectionExpressionOperation expression)
                foreach (var element in expression.Elements) {
                    var item = Unwrap(element);
                    if (item is not IObjectCreationOperation && state.Written(item.Type) is { } inExpression)
                        return inExpression;
                }
            else if (value is not IObjectCreationOperation and not IWithOperation &&
                     (state.Written(value.Type) ?? state.Written(ElementType(value.Type))) is { } entity)
                return entity;
        }

        return null;
    }

    // Whether an argument creates the entity where it is passed, which AnalyzeCreation reports.
    private static bool CreatesInPlace(IInvocationOperation invocation, EntityWriters state) {
        return invocation.Arguments.Any(argument => Unwrap(argument.Value) switch {
            IArrayCreationOperation { Initializer: { } initializer } => initializer.ElementValues.Any(Creates),
            ICollectionExpressionOperation expression => expression.Elements.Any(Creates),
            var value => Creates(value)
        });

        bool Creates(IOperation operation) =>
            Unwrap(operation) is IObjectCreationOperation or IWithOperation && state.Written(Unwrap(operation).Type) is not null;
    }

    private static void Report(OperationAnalysisContext context, EntityWriters state, INamedTypeSymbol entity, string what) {
        if (InExpressionTree(context.Operation))
            return; // A query that projects into the entity reads it.

        var writer = state.WriterOf(entity)!;
        INamedTypeSymbol? outermost = null;
        var modelCode = false;
        for (var type = context.ContainingSymbol as INamedTypeSymbol ?? context.ContainingSymbol.ContainingType;
             type is not null;
             type = type.ContainingType) {
            if (!type.IsStatic && state.WriterOf(type) == writer)
                return; // A method of the entity, or of another entity of the same writer.

            modelCode |= DerivesFrom(type, state.DbContext) || Implements(type, state.EntityTypeConfiguration);
            outermost = type;
        }

        var owner = outermost is null ? null : state.OwnerOfLocal(outermost);
        if (owner == writer)
            return;

        var location = context.Operation.Syntax.GetLocation();
        if (owner is not null)
            context.ReportDiagnostic(
                Diagnostic.Create(WrittenByAnotherModule, location, owner, entity.Name, what, writer));
        else if (!modelCode)
            context.ReportDiagnostic(Diagnostic.Create(WrittenOutsideModules, location, entity.Name, what, writer,
                outermost?.Name ?? "the code"));
    }

    private static bool InExpressionTree(IOperation operation) {
        for (var current = operation.Parent; current is not null; current = current.Parent)
            if (current.Type is INamedTypeSymbol { Name: "Expression", TypeArguments.Length: 1 } type &&
                IsIn(type, "System.Linq.Expressions"))
                return true;

        return false;
    }

    private static IEnumerable<IOperation> TupleElements(IOperation target) {
        if (target is not ITupleOperation tuple)
            return [target];

        return tuple.Elements.SelectMany(TupleElements);
    }

    private static IOperation Unwrap(IOperation operation) {
        while (operation is IConversionOperation conversion)
            operation = conversion.Operand;

        return operation;
    }

    private static ITypeSymbol? ElementType(ITypeSymbol? type) {
        if (type is IArrayTypeSymbol array)
            return array.ElementType;
        if (type is null || type.SpecialType == SpecialType.System_String)
            return null;

        return new[] { type }.Concat(type.AllInterfaces).OfType<INamedTypeSymbol>().FirstOrDefault(static candidate =>
                candidate.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T ||
                (candidate is { Name: "IAsyncEnumerable", Arity: 1 } && IsIn(candidate, "System.Collections.Generic")))
            ?.TypeArguments[0];
    }

    private static bool IsIn(ISymbol symbol, string ns) => symbol.ContainingNamespace?.ToDisplayString() == ns;

    private static bool DerivesFrom(ITypeSymbol? type, INamedTypeSymbol? baseType) {
        if (baseType is null)
            return false;

        for (var current = type; current is not null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, baseType))
                return true;

        return false;
    }

    internal static bool Implements(ITypeSymbol type, INamedTypeSymbol? genericInterface) =>
        genericInterface is not null && type.AllInterfaces.Any(candidate =>
            SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, genericInterface));

    private static List<ModuleScanner.Module> CollectModules(Compilation compilation, CancellationToken ct) {
        var modules = new List<ModuleScanner.Module>();
        var appModule = compilation.GetTypeByMetadataName(ElarionGeneratorConventions.AppModuleAttribute);
        var pending = new Stack<INamespaceSymbol>();
        pending.Push(compilation.Assembly.GlobalNamespace);
        while (pending.Count > 0) {
            ct.ThrowIfCancellationRequested();
            var ns = pending.Pop();
            foreach (var type in ns.GetTypeMembers())
            foreach (var attribute in type.GetAttributes())
                if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, appModule) &&
                    attribute.ConstructorArguments.FirstOrDefault().Value is string name) {
                    modules.Add(new ModuleScanner.Module(name,
                        ns.IsGlobalNamespace ? string.Empty : ns.ToDisplayString(), string.Empty, string.Empty));
                    break;
                }

            foreach (var nested in ns.GetNamespaceMembers())
                pending.Push(nested);
        }

        return modules;
    }

    private static ImmutableHashSet<string> VisibleModules(Compilation compilation,
        IReadOnlyList<ModuleScanner.Module> modules) {
        var names = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var module in modules)
            names.Add(module.Name);
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols) {
            foreach (var module in ModuleMembership.ImplementationModulesOf(assembly))
                names.Add(module);
            if (ModuleMembership.ReadAssemblyModule(assembly) is { } named)
                names.Add(named.Name);
        }

        return names.ToImmutable();
    }
}

/// <summary>What one compilation says about entities with a writer: the symbols, its modules, and the writer of each type.</summary>
internal sealed record EntityWriters(
    INamedTypeSymbol WrittenBy,
    ModuleMembership.AssemblyModule? AssemblyModule,
    IReadOnlyList<ModuleScanner.Module> Modules,
    ImmutableHashSet<string>? VisibleModules,
    INamedTypeSymbol? DbContext,
    INamedTypeSymbol? DbSet,
    INamedTypeSymbol? EntityTypeConfiguration,
    INamedTypeSymbol? SqlSession,
    INamedTypeSymbol Collection) {
    // Asked for every assignment and creation of the compilation, and almost always answered with nothing.
    private readonly ConcurrentDictionary<INamedTypeSymbol, string?> _writers = new(SymbolEqualityComparer.Default);

    /// <summary>The type as an entity with a writer, or <see langword="null"/>.</summary>
    public INamedTypeSymbol? Written(ITypeSymbol? type) {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            type = nullable.TypeArguments[0];
        if (type is ITypeParameterSymbol parameter)
            return parameter.ConstraintTypes.Select(Written).FirstOrDefault(static t => t is not null);

        return type is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } named &&
               WriterOf(named) is not null
            ? named
            : null;
    }

    /// <summary>The module the type's own or its nearest base type's <c>[WrittenBy]</c> names.</summary>
    public string? WriterOf(INamedTypeSymbol type) =>
        _writers.GetOrAdd(type.OriginalDefinition, definition => {
            for (INamedTypeSymbol? current = definition; current is not null; current = current.BaseType)
                foreach (var attribute in current.GetAttributes())
                    if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, WrittenBy))
                        return attribute.ConstructorArguments.FirstOrDefault().Value as string;

            return null;
        });

    /// <summary>The module a type of this assembly belongs to.</summary>
    public string? OwnerOfLocal(INamedTypeSymbol type) =>
        AssemblyModule?.Name ?? ModuleScanner.FindBest(
            type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty,
            Modules)?.Name;

    /// <summary>Whether other modules may reference the type although a module declares it.</summary>
    public bool IsPublished(INamedTypeSymbol type) =>
        AssemblyModule is { IsContracts: true } || type.GetAttributes().Any(static attribute =>
            attribute.AttributeClass?.ToDisplayString() == ElarionGeneratorConventions.ModuleContractAttribute);

    public bool IsCollection(ITypeSymbol? type) => type is INamedTypeSymbol named &&
        (SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, Collection) || EntityWriterAnalyzer.Implements(named, Collection));
}
