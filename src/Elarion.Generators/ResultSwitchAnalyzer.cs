using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Elarion.Generators;

/// <summary>
/// ELRPC032: a <c>switch</c> over a result with declared errors (<c>Result&lt;T, TError1, …&gt;</c>) that leaves a case
/// unhandled: the value, a declared error, or <c>AppError</c>. Reported for a <c>switch</c> statement, and for a
/// <c>switch</c> expression whose catch-all arm throws.
/// </summary>
/// <remarks>
/// <para>
/// A handler that gains a declared error must be seen by every caller that switches over its result (ADR-0210). The
/// compiler says so for a <c>switch</c> expression without a catch-all (CS8509, which the package's build file makes
/// an error). It says nothing for a <c>switch</c> statement, and nothing for an expression that ends in
/// <c>_ => throw</c>, so this analyzer does.
/// </para>
/// <para>
/// A section or an arm handles a case when it has no <c>when</c> clause and a pattern every value of that case
/// matches: the case's type or a type it converts to, with or without members that are taken apart by patterns that
/// always match (<c>NotFound(var id)</c>, <c>NotFound { Id: var id }</c>), <c>var</c>, a discard, one side of an
/// <c>or</c>, or <c>not</c> a type no value of the case can have. A pattern that tests a member
/// (<c>NotFound { Id: 1 }</c>) handles only some values, so it does not count.
/// </para>
/// <para>
/// A catch-all is a <c>default</c> section or a pattern that names no case of the result (<c>_</c>, <c>var</c>,
/// <c>{ }</c>, <c>object</c>, <c>not …</c>). It handles the remaining cases, unless its section or arm can only leave
/// by throwing: that treats them as unreachable and would hide every case added later. To satisfy the compiler after
/// a statement whose sections all return (CS0161), throw after the <c>switch</c>, not in a catch-all.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ResultSwitchAnalyzer : DiagnosticAnalyzer {
    /// <summary>The diagnostic id.</summary>
    public const string DiagnosticId = "ELRPC032";

    private const string AppErrorMetadataName = "Elarion.Abstractions.AppError";

    private static readonly DiagnosticDescriptor MissingCase = new(
        DiagnosticId,
        "Switch over a result misses a case",
        "The switch over '{0}' does not handle {1}; handle each case, or add a catch-all that does more than throw",
        "Elarion.Operations",
        DiagnosticSeverity.Error,
        true,
        "A result with declared errors is a closed set of cases: the value, each declared error and AppError. The "
        + "compiler checks a switch expression over it (CS8509) and not a switch statement, so a handler that gains a "
        + "declared error would change no build of a caller that reads its result with a statement. A catch-all "
        + "(default, _, var, a type that is no case) that can only throw does not count as handling the remaining "
        + "cases, in a statement or an expression, because it would hide every case added later.");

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

            start.RegisterSyntaxNodeAction(node => AnalyzeStatement(node, appError), SyntaxKind.SwitchStatement);
            start.RegisterSyntaxNodeAction(node => AnalyzeExpression(node, appError), SyntaxKind.SwitchExpression);
        });
    }

    private static void AnalyzeStatement(SyntaxNodeAnalysisContext context, INamedTypeSymbol appError) {
        var statement = (SwitchStatementSyntax)context.Node;
        if (Cases(statement.Expression, appError, context) is not { } cases)
            return;

        var reader = new Reader(context, cases.All);
        foreach (var section in statement.Sections) {
            // Decided once per section, and only when a catch-all asks.
            bool? onlyThrows = null;
            foreach (var label in section.Labels)
                switch (label) {
                    case DefaultSwitchLabelSyntax:
                        if (!(onlyThrows ??= OnlyThrows(section, context)))
                            return;
                        break;
                    case CasePatternSwitchLabelSyntax { WhenClause: null } pattern:
                        if (!reader.IsCatchAll(pattern.Pattern) || !(onlyThrows ??= OnlyThrows(section, context)))
                            reader.Handle(pattern.Pattern);
                        break;
                    // `case ClientNotFound:` parses as a constant label and binds to the type.
                    case CaseSwitchLabelSyntax constant when reader.NamedType(constant.Value) is { } type:
                        if (reader.IsCase(type) || !(onlyThrows ??= OnlyThrows(section, context)))
                            reader.Remove(type);
                        break;
                }
        }

        Report(context, statement.SwitchKeyword, cases.Governing, reader.Missing);
    }

    // The compiler judges an expression (CS8509), and more finely than this rule: it knows when several arms that
    // test a member cover a case together. So an expression is this rule's only where the compiler stays silent:
    // behind a catch-all arm that throws.
    private static void AnalyzeExpression(SyntaxNodeAnalysisContext context, INamedTypeSymbol appError) {
        var expression = (SwitchExpressionSyntax)context.Node;
        if (Cases(expression.GoverningExpression, appError, context) is not { } cases)
            return;

        var reader = new Reader(context, cases.All);
        var hidden = false;
        foreach (var arm in expression.Arms) {
            if (arm.WhenClause is not null)
                continue;

            if (arm.Expression is ThrowExpressionSyntax && reader.IsCatchAll(arm.Pattern))
                hidden = true;
            else
                reader.Handle(arm.Pattern);
        }

        if (hidden)
            Report(context, expression.SwitchKeyword, cases.Governing, reader.Missing);
    }

    private static (ITypeSymbol Governing, List<ITypeSymbol> All)? Cases(
        ExpressionSyntax governingExpression, INamedTypeSymbol appError, SyntaxNodeAnalysisContext context) {
        var governing = context.SemanticModel.GetTypeInfo(governingExpression, context.CancellationToken).Type;
        if (governing is null || !ErrorUnionShape.TryRead(governing, out var value, out var errors))
            return null;

        var all = new List<ITypeSymbol>(errors.Length + 2) { value };
        all.AddRange(errors);
        all.Add(appError);
        return (governing, all);
    }

    private static void Report(
        SyntaxNodeAnalysisContext context, SyntaxToken keyword, ITypeSymbol governing, List<ITypeSymbol> missing) {
        if (missing.Count == 0)
            return;

        var names = string.Join(", ", missing.Select(static type =>
            $"'{type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}'"));
        context.ReportDiagnostic(Diagnostic.Create(
            MissingCase, keyword.GetLocation(),
            governing.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), names));
    }

    // Whether the section can leave only by throwing: no return, no break or goto out of it, and its end is not reached.
    private static bool OnlyThrows(SwitchSectionSyntax section, SyntaxNodeAnalysisContext context) {
        if (section.Statements.Count == 0)
            return false;

        var flow = context.SemanticModel.AnalyzeControlFlow(section.Statements[0], section.Statements[section.Statements.Count - 1]);
        return flow is { Succeeded: true, EndPointIsReachable: false }
               && flow.ReturnStatements.IsEmpty
               && flow.ExitPoints.IsEmpty;
    }

    /// <summary>Reads the patterns of one switch against the cases of its result.</summary>
    private sealed class Reader(SyntaxNodeAnalysisContext context, List<ITypeSymbol> cases) {
        // The cases start out missing; the list is the switch's own, so handled cases leave it.
        private readonly ITypeSymbol[] _cases = cases.ToArray();

        public List<ITypeSymbol> Missing { get; } = cases;

        /// <summary>The cases every value of which the pattern matches leave the list.</summary>
        public void Handle(PatternSyntax pattern) {
            Missing.RemoveAll(@case => Matches(pattern, @case));
        }

        public void Remove(ITypeSymbol matched) {
            Missing.RemoveAll(@case => ConvertsTo(@case, matched));
        }

        public bool IsCase(ITypeSymbol type) {
            foreach (var @case in _cases)
                if (SymbolEqualityComparer.Default.Equals(@case, type))
                    return true;

            return false;
        }

        public ITypeSymbol? NamedType(ExpressionSyntax expression) {
            var symbol = context.SemanticModel.GetSymbolInfo(expression, context.CancellationToken).Symbol;
            return symbol is ITypeSymbol and not IErrorTypeSymbol ? (ITypeSymbol)symbol : null;
        }

        /// <summary>
        /// Whether the pattern names no case of the result, so that it would match a case added later as well:
        /// <c>_</c>, <c>var</c>, <c>{ }</c>, <c>not …</c>, or a type that is not itself a case (<c>object</c>, an
        /// interface the errors share).
        /// </summary>
        public bool IsCatchAll(PatternSyntax pattern) {
            return pattern switch {
                ParenthesizedPatternSyntax parenthesized => IsCatchAll(parenthesized.Pattern),
                BinaryPatternSyntax binary when binary.IsKind(SyntaxKind.OrPattern) =>
                    IsCatchAll(binary.Left) || IsCatchAll(binary.Right),
                BinaryPatternSyntax binary => IsCatchAll(binary.Left) && IsCatchAll(binary.Right),
                DiscardPatternSyntax or VarPatternSyntax or UnaryPatternSyntax => true,
                DeclarationPatternSyntax declaration => IsNoCase(TypeOf(declaration.Type)),
                TypePatternSyntax type => IsNoCase(TypeOf(type.Type)),
                RecursivePatternSyntax recursive => recursive.Type is null || IsNoCase(TypeOf(recursive.Type)),
                ConstantPatternSyntax constant => NamedType(constant.Expression) is { } named && !IsCase(named),
                _ => false
            };
        }

        private bool IsNoCase(ITypeSymbol? type) {
            return type is not (null or IErrorTypeSymbol) && !IsCase(type);
        }

        // Whether every value of `input` matches the pattern. A value is never null here: a case of a result is not,
        // and a member that could be is the compiler's to report. `input` is null where it is not known, which only
        // a pattern that names a type needs.
        private bool Matches(PatternSyntax pattern, ITypeSymbol? input) {
            switch (pattern) {
                case ParenthesizedPatternSyntax parenthesized:
                    return Matches(parenthesized.Pattern, input);
                case BinaryPatternSyntax binary when binary.IsKind(SyntaxKind.OrPattern):
                    return Matches(binary.Left, input) || Matches(binary.Right, input);
                case BinaryPatternSyntax binary:
                    return Matches(binary.Left, input) && Matches(binary.Right, input);
                case DiscardPatternSyntax or VarPatternSyntax:
                    return true;
                case UnaryPatternSyntax { Pattern: ConstantPatternSyntax { Expression: LiteralExpressionSyntax literal } }
                    when literal.IsKind(SyntaxKind.NullLiteralExpression):
                    return true;
                // `not AppError` matches every value of a type that can never be an AppError.
                case UnaryPatternSyntax { Pattern: var negated }:
                    return input is not null && Negated(negated) is { } excluded
                           && !context.Compilation.ClassifyConversion(input, excluded).Exists
                           && !context.Compilation.ClassifyConversion(excluded, input).Exists;
                case DeclarationPatternSyntax declaration:
                    return ConvertsTo(input, TypeOf(declaration.Type));
                case TypePatternSyntax type:
                    return ConvertsTo(input, TypeOf(type.Type));
                // `Refused { }`, `Refused(var id)` and `Refused { Id: var id }` match every value of the type; a
                // pattern that tests a member or a position matches only some.
                case RecursivePatternSyntax recursive:
                    return (recursive.Type is null || ConvertsTo(input, TypeOf(recursive.Type)))
                           && AllMatch(recursive);
                // `ClientNotFound` inside an `or` is a constant pattern that names a type.
                case ConstantPatternSyntax constant:
                    return NamedType(constant.Expression) is { } named && ConvertsTo(input, named);
                default:
                    return false;
            }
        }

        private bool AllMatch(RecursivePatternSyntax recursive) {
            if (recursive.PropertyPatternClause is { } properties)
                foreach (var subpattern in properties.Subpatterns)
                    if (!Matches(subpattern.Pattern, InputOf(subpattern, null, 0)))
                        return false;

            if (recursive.PositionalPatternClause is { } positions)
                for (var index = 0; index < positions.Subpatterns.Count; index++)
                    if (!Matches(positions.Subpatterns[index].Pattern, InputOf(positions.Subpatterns[index], positions, index)))
                        return false;

            return true;
        }

        // The type of the member a subpattern reads. The model answers a pattern's input type as its Type; a compiler
        // that could not bind the pattern against its own input still knows the member and the Deconstruct method.
        private ITypeSymbol? InputOf(SubpatternSyntax subpattern, PositionalPatternClauseSyntax? positions, int index) {
            var model = context.SemanticModel;
            if (model.GetTypeInfo(subpattern.Pattern, context.CancellationToken).Type is { } input and not IErrorTypeSymbol)
                return input;

            if (subpattern.NameColon is { } name)
                return model.GetSymbolInfo(name.Name, context.CancellationToken).Symbol switch {
                    IPropertySymbol property => property.Type,
                    IFieldSymbol field => field.Type,
                    IParameterSymbol parameter => parameter.Type,
                    _ => null
                };

            return positions is not null
                   && model.GetSymbolInfo(positions, context.CancellationToken).Symbol is IMethodSymbol deconstruct
                   && index < deconstruct.Parameters.Length
                ? deconstruct.Parameters[index].Type
                : null;
        }

        // The type a `not` pattern excludes, when it excludes every value of one type and nothing else.
        private ITypeSymbol? Negated(PatternSyntax pattern) {
            var type = pattern switch {
                ParenthesizedPatternSyntax parenthesized => Negated(parenthesized.Pattern),
                TypePatternSyntax named => TypeOf(named.Type),
                ConstantPatternSyntax constant => NamedType(constant.Expression),
                _ => null
            };
            return type is null or IErrorTypeSymbol ? null : type;
        }

        private ITypeSymbol? TypeOf(TypeSyntax syntax) {
            return context.SemanticModel.GetTypeInfo(syntax, context.CancellationToken).Type;
        }

        private bool ConvertsTo(ITypeSymbol? from, ITypeSymbol? to) {
            if (from is null or IErrorTypeSymbol || to is null or IErrorTypeSymbol)
                return false;

            var conversion = context.Compilation.ClassifyConversion(from, to);
            return conversion.IsIdentity || (conversion.IsImplicit && (conversion.IsReference || conversion.IsBoxing));
        }
    }
}
