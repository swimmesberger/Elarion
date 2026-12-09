using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Elarion.Generators;

/// <summary>
/// Warns on a database connection a module's code opens past the SQL session (<c>ELMOD028</c>, ADR-0181): such a
/// connection takes on no module role on a host that enforces module boundaries, runs outside the scope's unit of work,
/// and on a superuser login reads every module's tables. The module boundary stops accidental coupling; a connection opened
/// on purpose is suppressed where it is opened, with its reason.
/// </summary>
/// <remarks>
/// <para>
/// Reported, in a type of a module (the membership rule of ADR-0140: the module the assembly names with
/// <c>[assembly: ModulePart]</c>, else the module whose <c>[AppModule]</c> namespace contains the type):
/// <c>OpenConnection</c>, <c>OpenConnectionAsync</c>, <c>CreateConnection</c>, <c>CreateCommand</c> and
/// <c>CreateBatch</c> on a <c>DbDataSource</c> or a type derived from it (<c>NpgsqlDataSource</c>); <c>new
/// NpgsqlConnection(…)</c>; and an EF Core context the session does not enlist.
/// </para>
/// <para>
/// The rule for a context follows how one enlists: <c>AddElarionDbContext</c> registers it scoped, and its registration
/// enlists it in the scope's session when the container creates it, so a context the code injects or resolves is enlisted.
/// One it constructs (<c>new AppDbContext(options)</c>) or creates from a factory
/// (<c>IDbContextFactory&lt;T&gt;.CreateDbContext</c> or <c>CreateDbContextAsync</c>; Elarion registers none) is not.
/// A construction inside an <c>IDesignTimeDbContextFactory&lt;T&gt;</c>, which only the EF Core tools call, is not
/// reported. Generated code and code in no module are not analyzed.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ModuleConnectionAnalyzer : DiagnosticAnalyzer {
    private const string DbDataSourceMetadataName = "System.Data.Common.DbDataSource";
    private const string NpgsqlConnectionMetadataName = "Npgsql.NpgsqlConnection";
    private const string DbContextMetadataName = "Microsoft.EntityFrameworkCore.DbContext";
    private const string DbContextFactoryMetadataName = "Microsoft.EntityFrameworkCore.IDbContextFactory`1";
    private const string DesignTimeFactoryMetadataName =
        "Microsoft.EntityFrameworkCore.Design.IDesignTimeDbContextFactory`1";

    private static readonly DiagnosticDescriptor ConnectionPastTheSession = new(
        "ELMOD028",
        "A module opens a database connection past the SQL session",
        "Module '{0}' opens a database connection past the SQL session ({1}): its statements take on no module role, run "
        + "outside the scope's unit of work, and with a superuser login read every module's tables. Use the scope's "
        + "ISqlSession or injected DbContext, run the work as a scheduled job or in a handler, or suppress this warning "
        + "where the connection is meant to go around the session.",
        "Elarion.Modules",
        DiagnosticSeverity.Warning,
        true,
        "The module boundary stops one module from coupling to another's data by accident (ADR-0181). Every path the "
        + "framework runs a module's code on uses the scope's SQL session, which takes on the module's database role on a "
        + "host that enforces module boundaries (ADR-0172). A connection opened from a DbDataSource, a new "
        + "NpgsqlConnection, and an EF Core context constructed with new or created from an IDbContextFactory do not: "
        + "they run with the login's own rights and outside the request's transaction. An EF Core context registered "
        + "with AddElarionDbContext and injected or resolved from the scope is enlisted in the session and is not "
        + "reported; neither is code in no module, generated code, or a construction inside an "
        + "IDesignTimeDbContextFactory.");

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray =
        ImmutableArray.Create(ConnectionPastTheSession);

    private static readonly ImmutableHashSet<string> DataSourceMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal, "OpenConnection", "OpenConnectionAsync", "CreateConnection", "CreateCommand",
        "CreateBatch");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start => {
            var compilation = start.Compilation;
            var appModule = compilation.GetTypeByMetadataName(ElarionGeneratorConventions.AppModuleAttribute);
            if (appModule is null)
                return;

            var symbols = new Symbols(
                compilation.GetTypeByMetadataName(DbDataSourceMetadataName),
                compilation.GetTypeByMetadataName(NpgsqlConnectionMetadataName),
                compilation.GetTypeByMetadataName(DbContextMetadataName),
                compilation.GetTypeByMetadataName(DbContextFactoryMetadataName),
                compilation.GetTypeByMetadataName(DesignTimeFactoryMetadataName));
            if (symbols is { DataSource: null, NpgsqlConnection: null, DbContext: null })
                return;

            var assemblyModule = ModuleMembership.ReadAssemblyModule(compilation.Assembly);
            if (assemblyModule is { IsContracts: true })
                return; // A contract assembly opens nothing; it holds contracts.

            var modules = assemblyModule is null
                ? CollectModules(compilation.Assembly.GlobalNamespace, appModule, start.CancellationToken)
                : [];
            if (assemblyModule is null && modules.Count == 0)
                return;

            var membership = new Membership(assemblyModule?.Name, modules);
            start.RegisterOperationAction(
                operation => AnalyzeInvocation(operation, symbols, membership), OperationKind.Invocation);
            start.RegisterOperationAction(
                operation => AnalyzeCreation(operation, symbols, membership), OperationKind.ObjectCreation);
        });
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, Symbols symbols, Membership membership) {
        var method = ((IInvocationOperation)context.Operation).TargetMethod;
        string? what = null;
        if (symbols.DataSource is { } dataSource && DataSourceMethods.Contains(method.Name) &&
            DerivesFrom(method.ContainingType, dataSource))
            what = $"{method.ContainingType.Name}.{method.Name}";
        else if (symbols.ContextFactory is { } factory && method.Name is "CreateDbContext" or "CreateDbContextAsync" &&
                 Implements(method.ContainingType, factory))
            what = $"IDbContextFactory.{method.Name}";

        if (what is not null)
            Report(context, membership, what);
    }

    private static void AnalyzeCreation(OperationAnalysisContext context, Symbols symbols, Membership membership) {
        if (((IObjectCreationOperation)context.Operation).Type is not INamedTypeSymbol type)
            return;

        if (symbols.NpgsqlConnection is { } connection && DerivesFrom(type, connection)) {
            Report(context, membership, $"new {type.Name}");
            return;
        }

        if (symbols.DbContext is not { } dbContext || !DerivesFrom(type, dbContext))
            return;

        // A design-time factory builds the context for the EF Core tools, never for the application.
        if (symbols.DesignTimeFactory is { } designTime && ContainingTypes(context.ContainingSymbol)
                .Any(containing => Implements(containing, designTime)))
            return;

        Report(context, membership, $"new {type.Name}, a context the session does not enlist");
    }

    private static void Report(OperationAnalysisContext context, Membership membership, string what) {
        var owner = ContainingTypes(context.ContainingSymbol).LastOrDefault() is { } outermost
            ? membership.OwnerOf(outermost)
            : null;
        if (owner is null)
            return;

        context.ReportDiagnostic(Diagnostic.Create(ConnectionPastTheSession, context.Operation.Syntax.GetLocation(),
            owner, what));
    }

    // The type that holds the operation, then the types that contain it, innermost first.
    private static IEnumerable<INamedTypeSymbol> ContainingTypes(ISymbol? symbol) {
        for (var type = symbol as INamedTypeSymbol ?? symbol?.ContainingType; type is not null; type = type.ContainingType)
            yield return type;
    }

    private static bool DerivesFrom(ITypeSymbol? type, INamedTypeSymbol baseType) {
        for (var current = type; current is not null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, baseType))
                return true;

        return false;
    }

    private static bool Implements(ITypeSymbol? type, INamedTypeSymbol genericInterface) {
        if (type is null)
            return false;
        if (SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, genericInterface))
            return true;

        foreach (var candidate in type.AllInterfaces)
            if (SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, genericInterface))
                return true;

        return false;
    }

    private static List<ModuleScanner.Module> CollectModules(INamespaceSymbol root, INamedTypeSymbol appModule,
        CancellationToken ct) {
        var modules = new List<ModuleScanner.Module>();
        var pending = new Stack<INamespaceSymbol>();
        pending.Push(root);
        while (pending.Count > 0) {
            ct.ThrowIfCancellationRequested();
            var ns = pending.Pop();
            foreach (var type in ns.GetTypeMembers())
            foreach (var attribute in type.GetAttributes()) {
                if (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, appModule) ||
                    attribute.ConstructorArguments.Length == 0 ||
                    attribute.ConstructorArguments[0].Value is not string name)
                    continue;

                modules.Add(new ModuleScanner.Module(name, ns.IsGlobalNamespace ? string.Empty : ns.ToDisplayString(),
                    string.Empty, string.Empty));
                break;
            }

            foreach (var nested in ns.GetNamespaceMembers())
                pending.Push(nested);
        }

        return modules;
    }

    private sealed record Symbols(
        INamedTypeSymbol? DataSource,
        INamedTypeSymbol? NpgsqlConnection,
        INamedTypeSymbol? DbContext,
        INamedTypeSymbol? ContextFactory,
        INamedTypeSymbol? DesignTimeFactory);

    private sealed class Membership(string? assemblyModule, IReadOnlyList<ModuleScanner.Module> modules) {
        /// <summary>The module the assembly names, or the module whose namespace contains the top-level type.</summary>
        public string? OwnerOf(INamedTypeSymbol type) {
            if (assemblyModule is not null)
                return assemblyModule;

            var ns = type.ContainingNamespace is { IsGlobalNamespace: false } containing
                ? containing.ToDisplayString()
                : string.Empty;
            return ModuleScanner.FindBest(ns, modules)?.Name;
        }
    }
}
