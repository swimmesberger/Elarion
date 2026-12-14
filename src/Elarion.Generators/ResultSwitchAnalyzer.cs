using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Elarion.Generators;

/// <summary>
/// ELRPC032: a <c>switch</c> statement over a result with declared errors (<c>Result&lt;T, TError1, …&gt;</c>) that
/// leaves a case without a section: the value, a declared error, or <c>AppError</c>.
/// </summary>
/// <remarks>
/// <para>
/// A handler that gains a declared error must be seen by every caller that switches over its result (ADR-0210). The
/// compiler says so for a <c>switch</c> expression (CS8509, which the package's build file makes an error) and says
/// nothing for a <c>switch</c> statement, so this analyzer does.
/// </para>
/// <para>
/// A section handles a case when one of its labels has no <c>when</c> clause and a pattern every value of that case
/// matches: the case's type, a type it converts to, <c>var</c>, a discard, one side of an <c>or</c>, or <c>not</c> a
/// type no value of the case can have. A
/// <c>default</c> section handles the remaining cases, as <c>_</c> does in an expression, unless it only throws: that
/// section is what the compiler asks for when every other section returns (CS0161), and it would hide every case added
/// later.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ResultSwitchAnalyzer : DiagnosticAnalyzer {
    /// <summary>The diagnostic id.</summary>
    public const string DiagnosticId = "ELRPC032";

    private const string AppErrorMetadataName = "Elarion.Abstractions.AppError";

    private static readonly DiagnosticDescriptor MissingCase = new(
        DiagnosticId,
        "Switch statement over a result misses a case",
        "The switch over '{0}' has no section for {1}; add one for each case, or a default section that does more than "
        + "throw",
        "Elarion.Operations",
        DiagnosticSeverity.Error,
        true,
        "A result with declared errors is a closed set of cases: the value, each declared error and AppError. The "
        + "compiler checks a switch expression over it (CS8509) and not a switch statement, so a handler that gains a "
        + "declared error would change no build of a caller that reads its result with a statement. A default section "
        + "that only throws does not count as handling the remaining cases, because it would hide every case added "
        + "later.");

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray = ImmutableArray.Create(MissingCase);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start => {
            if (start.Compilation.GetTypeByMetadataName(AppErrorMetadataName) is not { } appError)
                return;

            start.RegisterSyntaxNodeAction(node => Analyze(node, appError), SyntaxKind.SwitchStatement);
        });
    }

    private static void Analyze(SyntaxNodeAnalysisContext context, INamedTypeSymbol appError) {
        var statement = (SwitchStatementSyntax)context.Node;
        var governing = context.SemanticModel.GetTypeInfo(statement.Expression, context.CancellationToken).Type;
        if (governing is null || !ErrorUnionShape.TryRead(governing, out var value, out var errors))
            return;

        var missing = new List<ITypeSymbol>(errors.Length + 2) { value };
        missing.AddRange(errors);
        missing.Add(appError);

        foreach (var section in statement.Sections)
        foreach (var label in section.Labels)
            switch (label) {
                case DefaultSwitchLabelSyntax when !OnlyThrows(section):
                    return;
                case CasePatternSwitchLabelSyntax { WhenClause: null } pattern:
                    Handle(pattern.Pattern, missing, context);
                    break;
                // `case ClientNotFound:` parses as a constant label and binds to the type.
                case CaseSwitchLabelSyntax constant
                    when context.SemanticModel.GetSymbolInfo(constant.Value, context.CancellationToken).Symbol
                        is ITypeSymbol type:
                    Remove(missing, type, context.Compilation);
                    break;
            }

        if (missing.Count == 0)
            return;

        var names = string.Join(", ", missing.Select(static type =>
            $"'{type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}'"));
        context.ReportDiagnostic(Diagnostic.Create(
            MissingCase, statement.SwitchKeyword.GetLocation(),
            governing.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), names));
    }

    // The cases every value of which the pattern matches leave the list.
    private static void Handle(PatternSyntax pattern, List<ITypeSymbol> missing, SyntaxNodeAnalysisContext context) {
        switch (pattern) {
            case ParenthesizedPatternSyntax parenthesized:
                Handle(parenthesized.Pattern, missing, context);
                break;
            case BinaryPatternSyntax binary when binary.IsKind(SyntaxKind.OrPattern):
                Handle(binary.Left, missing, context);
                Handle(binary.Right, missing, context);
                break;
            case DiscardPatternSyntax or VarPatternSyntax:
                missing.Clear();
                break;
            // `not AppError` matches every value of each case that can never be an AppError.
            case UnaryPatternSyntax { Pattern: var negated } when Negated(negated, context) is { } excluded:
                missing.RemoveAll(@case =>
                    !context.Compilation.ClassifyConversion(@case, excluded).Exists
                    && !context.Compilation.ClassifyConversion(excluded, @case).Exists);
                break;
            case DeclarationPatternSyntax declaration:
                Remove(missing, TypeOf(declaration.Type, context), context.Compilation);
                break;
            case TypePatternSyntax type:
                Remove(missing, TypeOf(type.Type, context), context.Compilation);
                break;
            // `Refused { }` matches every value of the type; a pattern on a member or a position matches only some.
            case RecursivePatternSyntax {
                PositionalPatternClause: null, PropertyPatternClause: null or { Subpatterns.Count: 0 }
            } recursive:
                if (recursive.Type is null)
                    missing.Clear();
                else
                    Remove(missing, TypeOf(recursive.Type, context), context.Compilation);
                break;
            // `case ClientNotFound:` inside an `or` is a constant pattern that names a type.
            case ConstantPatternSyntax constant
                when context.SemanticModel.GetSymbolInfo(constant.Expression, context.CancellationToken).Symbol
                    is ITypeSymbol named:
                Remove(missing, named, context.Compilation);
                break;
        }
    }

    // The type a `not` pattern excludes, when it excludes every value of one type and nothing else.
    private static ITypeSymbol? Negated(PatternSyntax pattern, SyntaxNodeAnalysisContext context) {
        var type = pattern switch {
            ParenthesizedPatternSyntax parenthesized => Negated(parenthesized.Pattern, context),
            TypePatternSyntax named => TypeOf(named.Type, context),
            ConstantPatternSyntax constant =>
                context.SemanticModel.GetSymbolInfo(constant.Expression, context.CancellationToken).Symbol as ITypeSymbol,
            _ => null
        };
        return type is null or IErrorTypeSymbol ? null : type;
    }

    private static ITypeSymbol? TypeOf(TypeSyntax syntax, SyntaxNodeAnalysisContext context) {
        return context.SemanticModel.GetTypeInfo(syntax, context.CancellationToken).Type;
    }

    private static void Remove(List<ITypeSymbol> missing, ITypeSymbol? matched, Compilation compilation) {
        if (matched is null or IErrorTypeSymbol)
            return;

        missing.RemoveAll(@case => {
            var conversion = compilation.ClassifyConversion(@case, matched);
            return conversion.IsIdentity || (conversion.IsImplicit && (conversion.IsReference || conversion.IsBoxing));
        });
    }

    private static bool OnlyThrows(SwitchSectionSyntax section) {
        return section.Statements.Count == 1 && section.Statements[0] switch {
            ThrowStatementSyntax => true,
            BlockSyntax { Statements.Count: 1 } block => block.Statements[0] is ThrowStatementSyntax,
            _ => false
        };
    }
}
