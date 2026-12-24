using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Sql.Generators;

/// <summary>
/// Declared queries (ADR-0194, spec 0043): plain SQL with <c>@name</c> placeholders in <c>[SqlQuery]</c> on a
/// <c>static partial</c> method, whose body this writes. The SQL is lexed here, once, into the text as written and the
/// text with <c>$n</c> numbered by first appearance; the body binds each placeholder's parameter once, in that order,
/// with the conversion an interpolated statement applies, and reads the rows by the record's mapping. A parameter is one
/// value, or a collection bound as one array value (spec 0102). A declared query
/// is a fixed-text statement for the descriptions and their checks (ADR-0159) and for the tenant check (ADR-0190).
/// <para>
/// What it answers follows what its statement returns (ADR-0197, spec 0047): rows into a SQL record, a single value or a
/// plain row type; the rows changed as <c>int</c>; or nothing.
/// </para>
/// <para>
/// A method that takes a <c>SqlBatch</c> instead of the session adds the statement to it and answers a
/// <c>SqlBatchResult</c> (ADR-0263, spec 0103): <c>SqlRecordMapperGenerator.BatchQueries.cs</c> writes its body.
/// </para>
/// </summary>
public sealed partial class SqlRecordMapperGenerator {
    private const string SqlQueryAttributeName = "Elarion.Sql.SqlQueryAttribute";
    private const string StatementSessionName = "Elarion.Sql.ISqlStatementSession";
    private const string BatchName = "Elarion.Sql.SqlBatch";
    private const string BatchResultName = "Elarion.Sql.SqlBatchResult";

    private static readonly DiagnosticDescriptor QueryPlaceholderMismatch = new(
        "ELSQL069",
        "A declared query's placeholders and parameters do not match",
        "{0}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor QueryMethodUnsupported = new(
        "ELSQL070",
        "The generator cannot write a declared query's method",
        "The declared query '{0}' {1}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor QueryTextUnsupported = new(
        "ELSQL071",
        "A declared query is not one statement with named placeholders",
        "The declared query's SQL {0}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor QueryAnswerMismatch = new(
        "ELSQL074",
        "A declared query's answer does not fit what its statement returns",
        "The declared query '{0}' answers {1}, and {2}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor QueryValueColumns = new(
        "ELSQL075",
        "A declared query's single value is not one result column",
        "The declared query '{0}' answers one value of '{1}' a row, and the schema snapshot describes its statement with "
        + "{2} result columns; select one column, or answer a [SqlRecord] or a plain row type",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor QueryRowTypeUnsupported = new(
        "ELSQL076",
        "A declared query's answer cannot be read as a plain row type",
        "The declared query '{0}' reads its rows into '{1}', which {2}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor QueryColumnUnread = new(
        "ELSQL077",
        "A result column of a declared query is read into no member",
        "The declared query '{0}' reads its rows into '{1}', which has no member for the result column '{2}'; select "
        + "only the columns it reads, or name the column after a member with AS",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor QueryArrayInList = new(
        "ELSQL078",
        "A declared query's array parameter stands where a list of values is expected",
        "The declared query '{0}' binds '@{1}' as one array value, which '{2}' takes for a single value of its list; write "
        + "'{3}'",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    /// <summary>What a declared query's statement returns, read from its text (spec 0047, FR-001).</summary>
    private enum QueryStatementKind {
        ReturnsRows,
        ChangesRows,
        Neither
    }

    /// <summary>What a declared query's method answers.</summary>
    private enum QueryAnswerShape {
        None,
        RowsChanged,
        Record,
        Value,
        PlainRow
    }

    /// <summary>How many rows the answer holds: <c>List&lt;T&gt;</c>, <c>T</c> or <c>T?</c>.</summary>
    private enum QueryCardinality {
        All,
        ExactlyOne,
        OneOrNone
    }

    /// <summary>
    /// The answer: its shape, how many rows, and the type of a row as the generated body names it (a record, the type
    /// argument of a single value's reader, a plain row type), with what reads it.
    /// </summary>
    private sealed record QueryAnswerModel(QueryAnswerShape Shape, QueryCardinality Cardinality, string ElementFqn, string Display) {
        // A single value or a list element that may be NULL: a nullable value type, or a reference type annotated
        // nullable or not annotated (FR-018).
        public bool Nullable { get; init; }

        // A single value, mapped as a column of its type is.
        public ColumnModel? Value { get; init; }

        public PlainRowModel? Row { get; init; }

        // Whether the query is added to a batch, and the type a SqlBatchResult<T> of it holds.
        public bool InBatch { get; init; }

        public string ResultFqn { get; init; } = "";

        // How a method that answers nothing is written, for the diagnostics that tell to.
        public string WithoutResult => InBatch ? "SqlBatchResult without a type argument" : "Task without a result";
    }

    /// <summary>A plain row type: whether it is built through its constructor, and its members in ordinal order.</summary>
    private sealed record PlainRowModel(EquatableArray<PlainMemberModel> Members);

    /// <summary>A member of a plain row type: a constructor parameter or an assigned property, and its column.</summary>
    private sealed record PlainMemberModel(string Name, string Column, string TypeFqn, bool IsParameter, bool Nullable, ColumnModel Value);

    private enum QueryParameterRole {
        // The first parameter: the session, or the batch the query is added to.
        Session,
        Value,
        Cancellation
    }

    /// <summary>A type around the method, as its partial declaration is written: <c>partial class Name&lt;T&gt;</c>.</summary>
    private sealed record QueryTypeModel(string Keyword, string Name);

    /// <summary>A parameter of the method, and what a value parameter binds as.</summary>
    private sealed record QueryParameterModel(string Name, string TypeFqn, QueryParameterRole Role, bool IsThis) {
        // A parameter that binds one value, mapped as a column of its type is: what it binds as, and the type it is sent
        // with. Null for an array parameter.
        public ColumnModel? Column { get; init; }

        // An array parameter (spec 0102). Null for one value.
        public QueryArrayModel? Array { get; init; }

        // Declared with 'params', which the implementing declaration repeats.
        public bool IsParams { get; init; }

        // Whether the value may be null, which an optional filter tests (spec 0044).
        public bool IsNullable => Array is { } array ? array.IsNullable : Column is { IsNullable: true };
    }

    /// <summary>
    /// An array parameter: a collection bound as one array value. Its element is mapped as a column of the element's
    /// type is; <paramref name="ElementFqn"/> is that type with its nullability, <paramref name="IsNullable"/> whether
    /// the collection itself may be null.
    /// </summary>
    private sealed record QueryArrayModel(ColumnModel Element, string ElementFqn, bool IsNullable);

    /// <summary>The method of a declared query, its SQL in both forms, and what is wrong with it.</summary>
    private sealed record DeclaredQueryModel(
        string Namespace,
        EquatableArray<QueryTypeModel> Types,
        string Accessibility,
        string Name,
        string ReturnTypeFqn,
        QueryAnswerModel Answer,
        QueryStatementKind Kind,
        EquatableArray<QueryParameterModel> Parameters,
        string NamedText,
        string PositionalText,
        string CatalogText,
        EquatableArray<string> Placeholders,
        EquatableArray<DiagnosticInfo> Diagnostics,
        LocationInfo Location) {
        public SqlProviderKind Provider { get; init; }

        public string ReaderNamespace { get; init; } = "";

        public bool AcrossTenants { get; init; }

        // The method as diagnostics name it: its type and its name.
        public string Label { get; init; } = "";

        // The parameters an optional filter tests, in the method's order: bit i of a variant's mask is the i-th
        // (spec 0044). Empty when the query runs as one text.
        public EquatableArray<string> Guards { get; init; } = EquatableArray<string>.Empty;

        public EquatableArray<QueryVariantModel> Variants { get; init; } = EquatableArray<QueryVariantModel>.Empty;

        // The conversions its parameters and answer use, registered with the assembly's (spec 0047), so a type only
        // declared queries use binds and reads as a record's column of it does (spec 0048).
        public EquatableArray<TypeRuleModel> TypeRules { get; init; } = EquatableArray<TypeRuleModel>.Empty;

        public EquatableArray<TextEnumModel> TextEnums { get; init; } = EquatableArray<TextEnumModel>.Empty;

        // A warning or a note (ELSQL072, ELSQL073) does not stop the generator writing the method.
        public bool Emit => !Diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error);

        // The sites the descriptions and the tenant check see: the text in the form of every fixed-text statement, its
        // placeholders @p0, @p1 by first appearance, which the describer derives the parameters of and plans (an
        // interpolated statement of the same SQL shares its description), and the record the method answers; one per
        // query variant when the query has them.
        public EquatableArray<StatementSiteModel> Sites => (Variants.Count == 0
                ? ImmutableArray.Create(Site(CatalogText))
                : Variants.Select(variant => Site(variant.CatalogText)).ToImmutableArray())
            .ToEquatableArray();

        private StatementSiteModel Site(string text) {
            return new StatementSiteModel(
                ImmutableArray.Create(new StatementPart(StatementPartKind.Literal, text, null, null, false)).ToEquatableArray(),
                Answer.Shape == QueryAnswerShape.Record ? Answer.ElementFqn : null, "", "", Location) {
                ReaderNamespace = ReaderNamespace,
                AcrossTenants = AcrossTenants,
                Declared = new DeclaredSiteModel(Label, Kind, Answer)
            };
        }
    }

    private static IncrementalValuesProvider<DeclaredQueryModel> InitializeDeclaredQueries(
        IncrementalGeneratorInitializationContext context) {
        var queries = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                SqlQueryAttributeName,
                static (node, _) => node is MethodDeclarationSyntax,
                static (ctx, cancellationToken) => ReadDeclaredQuery(ctx, cancellationToken))
            .Where(static model => model is not null)
            .Select(static (model, _) => model!)
            .WithTrackingName("SqlDeclaredQueries");

        context.RegisterSourceOutput(queries, static (spc, query) => {
            foreach (var diagnostic in query.Diagnostics) spc.ReportDiagnostic(diagnostic.ToDiagnostic());

            if (query.Emit) EmitDeclaredQuery(spc, query);
        });
        return queries;
    }

    private static DeclaredQueryModel? ReadDeclaredQuery(GeneratorAttributeSyntaxContext ctx,
        CancellationToken cancellationToken) {
        if (ctx.TargetSymbol is not IMethodSymbol method) return null;

        var attribute = ctx.Attributes[0];
        var sql = attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as string : null;
        var attributeSyntax = attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken);
        var location = LocationInfo.From(attributeSyntax?.GetLocation() ?? method.Locations.FirstOrDefault());
        var label = method.ContainingType.Name + "." + method.Name;
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();

        void Unsupported(string reason) {
            diagnostics.Add(DiagnosticInfo.Create(QueryMethodUnsupported, location, label, reason));
        }

        // The method and the types around it: the generator adds the body, so each must be partial.
        var syntax = (MethodDeclarationSyntax)ctx.TargetNode;
        if (!method.IsStatic || !method.IsPartialDefinition)
            Unsupported("must be 'static partial', declared without a body");
        if (method.IsGenericMethod) Unsupported("must not be generic");

        var types = new List<QueryTypeModel>();
        for (var type = method.ContainingType; type is not null; type = type.ContainingType) {
            var declaration = type.DeclaringSyntaxReferences.Select(r => r.GetSyntax(cancellationToken))
                .OfType<TypeDeclarationSyntax>().FirstOrDefault();
            if (declaration is null || !declaration.Modifiers.Any(SyntaxKind.PartialKeyword)) {
                Unsupported($"is declared in '{type.Name}', which must be 'partial'");
                break;
            }

            var keyword = declaration switch {
                RecordDeclarationSyntax recordSyntax when recordSyntax.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) => "record struct",
                RecordDeclarationSyntax => "record",
                _ => declaration.Keyword.ValueText
            };
            var name = type.TypeParameters.Length == 0
                ? type.Name
                : type.Name + "<" + string.Join(", ", type.TypeParameters.Select(static p => p.Name)) + ">";
            types.Insert(0, new QueryTypeModel(keyword, name));
        }

        // The answer: nothing, the rows changed, or the rows read into a record, a single value or a plain row type.
        var rules = TypeRules.Read(ctx.SemanticModel.Compilation);
        var inBatch = method.Parameters.Length > 0 && method.Parameters[0].Type.ToDisplayString() == BatchName;
        var answer = ReadQueryAnswer(method, inBatch, rules, label, location, diagnostics, out var answerProblem);
        if (answerProblem is not null) Unsupported(answerProblem);

        // The parameters: the session or the batch first, the cancellation token last, one value each in between.
        const string firstParameter = "must take the session (ISqlStatementSession), or a SqlBatch, as its first parameter";
        if (method.Parameters.Length == 0) Unsupported(firstParameter);

        var parameters = new List<QueryParameterModel>();
        for (var i = 0; i < method.Parameters.Length; i++) {
            var parameter = method.Parameters[i];
            var typeFqn = parameter.Type.ToDisplayString(PropertyTypeFormat);
            if (parameter.RefKind != RefKind.None) Unsupported($"takes '{parameter.Name}' by reference");

            if (i == 0) {
                if (!inBatch && !IsStatementSession(parameter.Type))
                    Unsupported(firstParameter);
                parameters.Add(new QueryParameterModel(parameter.Name, typeFqn,
                    QueryParameterRole.Session, method.IsExtensionMethod));
                continue;
            }

            if (i == method.Parameters.Length - 1 && parameter.Type.ToDisplayString() == "System.Threading.CancellationToken") {
                if (inBatch)
                    Unsupported($"takes the CancellationToken '{parameter.Name}', but only adds its statement; pass the token to the batch's RunAsync");
                parameters.Add(new QueryParameterModel(parameter.Name, typeFqn, QueryParameterRole.Cancellation, false));
                continue;
            }

            var column = ReadQueryValue(parameter.Type, parameter.Name, rules, location);
            string? refusal = null;
            var array = column is null ? ReadQueryArray(parameter, rules, location, out refusal) : null;
            if (column is null && array is null)
                Unsupported($"takes '{parameter.Name}' of type '{parameter.Type.ToDisplayString()}', "
                            + (refusal ?? "which is neither one value a column binds (a scalar, an enum or a type with a "
                                + "SQL converter) nor an array of them (T[], List<T>, IReadOnlyList<T> or "
                                + "IReadOnlyCollection<T>)"));
            parameters.Add(new QueryParameterModel(parameter.Name, typeFqn, QueryParameterRole.Value, false) {
                Column = column,
                Array = array,
                IsParams = parameter.IsParams
            });
        }

        // The SQL, lexed once: the placeholders in order of first appearance and the text with them numbered.
        var lexed = sql is null ? null : LexDeclaredQuery(sql);
        if (sql is null) {
            Unsupported("has no SQL");
        }
        else if (lexed!.Problem is { } problem) {
            diagnostics.Add(DiagnosticInfo.Create(QueryTextUnsupported, location, problem));
        }
        else if (diagnostics.Count == 0) {
            // A method of the wrong shape says so first; its parameters are not matched against a text it cannot run.
            var values = parameters.Where(static p => p.Role == QueryParameterRole.Value).Select(static p => p.Name).ToList();
            foreach (var placeholder in lexed.Placeholders)
                if (!values.Contains(placeholder))
                    diagnostics.Add(DiagnosticInfo.Create(QueryPlaceholderMismatch, location,
                        $"The placeholder '@{placeholder}' names no parameter of '{label}'"));
            foreach (var value in values)
                if (!lexed.Placeholders.Contains(value))
                    diagnostics.Add(DiagnosticInfo.Create(QueryPlaceholderMismatch, location,
                        $"The parameter '{value}' of '{label}' is named by no placeholder of its SQL"));

            var arrays = new HashSet<string>(parameters.Where(static p => p.Array is not null).Select(static p => p.Name),
                StringComparer.Ordinal);
            foreach (var (name, negated) in FindArraysInLists(sql, arrays))
                diagnostics.Add(DiagnosticInfo.Create(QueryArrayInList, location, label, name,
                    negated ? "NOT IN" : "IN", negated ? $"<> ALL(@{name})" : $"= ANY(@{name})"));
        }

        // The answer follows what the statement returns (ADR-0197): rows are read into the answer, the rows changed are an
        // int, and any statement may answer nothing.
        var kind = lexed is { Problem: null } ? lexed.Kind : QueryStatementKind.Neither;
        if (answer is not null && answerProblem is null && lexed is { Problem: null }) {
            if (FitAnswer(answer, lexed) is { } misfit)
                diagnostics.Add(DiagnosticInfo.Create(QueryAnswerMismatch, location, label, answer.Display, misfit));
            else if (answer is { Shape: QueryAnswerShape.Value, Cardinality: QueryCardinality.ExactlyOne }
                     && kind == QueryStatementKind.ChangesRows)
                answer = answer with { Shape = QueryAnswerShape.RowsChanged, Value = null };
        }

        answer ??= new QueryAnswerModel(QueryAnswerShape.None, QueryCardinality.All, "", "");

        // Optional filters fold into query variants (spec 0044), once the method and its text are sound.
        var fold = attribute.NamedArguments.FirstOrDefault(static a => a.Key == "FoldOptionalFilters").Value.Value is not false;
        var (guards, variants) = sql is not null && diagnostics.Count == 0
            ? ReadQueryVariants(sql, parameters, fold, label, location, diagnostics)
            : (EquatableArray<string>.Empty, EquatableArray<QueryVariantModel>.Empty);

        var enclosing = method.ContainingNamespace;
        return new DeclaredQueryModel(
            enclosing is { IsGlobalNamespace: false } ? enclosing.ToDisplayString() : "",
            types.ToImmutableArray().ToEquatableArray(),
            AccessibilityText(syntax),
            method.Name,
            method.ReturnType.ToDisplayString(PropertyTypeFormat),
            answer,
            kind,
            parameters.ToImmutableArray().ToEquatableArray(),
            sql ?? "",
            lexed?.PositionalText ?? "",
            lexed?.CatalogText ?? "",
            (lexed?.Placeholders ?? []).ToImmutableArray().ToEquatableArray(),
            diagnostics.ToImmutable().ToEquatableArray(),
            location) {
            ReaderNamespace = enclosing is { IsGlobalNamespace: false } ? enclosing.ToDisplayString() : "",
            AcrossTenants = SuppressesTenantCheck(method),
            Label = label,
            Provider = rules.Provider,
            Guards = guards,
            Variants = variants,
            TypeRules = rules.UsedRules(),
            TextEnums = rules.UsedTextEnums()
        };
    }

    private static bool IsStatementSession(ITypeSymbol type) {
        if (type.ToDisplayString() == StatementSessionName) return true;

        return type.AllInterfaces.Any(static i => i.ToDisplayString() == StatementSessionName);
    }

    private static string AccessibilityText(MethodDeclarationSyntax syntax) {
        var words = syntax.Modifiers
            .Where(static m => m.IsKind(SyntaxKind.PublicKeyword) || m.IsKind(SyntaxKind.InternalKeyword)
                                                                  || m.IsKind(SyntaxKind.ProtectedKeyword)
                                                                  || m.IsKind(SyntaxKind.PrivateKeyword))
            .Select(static m => m.ValueText);
        return string.Join(" ", words);
    }

    /// <summary>
    /// What the method answers (spec 0047): <c>Task</c> or <c>ValueTask</c>, or in a batch <c>SqlBatchResult</c> (spec
    /// 0103), without a result, or of <c>List&lt;T&gt;</c>, <c>T</c> or <c>T?</c>, where <c>T</c> is a SQL record, a single value (FR-008) or a plain row type (FR-009); an
    /// <c>int</c> is a single value until the statement's kind makes it the rows changed. Null with
    /// <paramref name="problem"/> for an answer of another shape (ELSQL070); a plain row type that cannot be read is
    /// reported as ELSQL076.
    /// </summary>
    private static QueryAnswerModel? ReadQueryAnswer(IMethodSymbol method, bool inBatch, TypeRules rules, string label,
        LocationInfo location, ImmutableArray<DiagnosticInfo>.Builder diagnostics, out string? problem) {
        problem = null;
        if (!IsAnswer(method.ReturnType, inBatch, out var answered)) {
            const string rows = "List<T>, T or T?, where T is a [SqlRecord], a single value or a plain row type";
            problem = inBatch
                ? "takes a SqlBatch, so it must answer SqlBatchResult, or SqlBatchResult<T> of " + rows
                : IsAnswer(method.ReturnType, true, out _)
                    ? "answers a SqlBatchResult, so it must take a SqlBatch as its first parameter"
                    : "must answer Task or ValueTask, without a result or of " + rows;
            return null;
        }

        if (answered is null)
            return new QueryAnswerModel(QueryAnswerShape.None, QueryCardinality.All, "", "no result") { InBatch = inBatch };

        return ReadQueryAnswerType(answered, method, rules, label, location, diagnostics, out problem) is { } model
            ? model with { InBatch = inBatch, ResultFqn = answered.ToDisplayString(PropertyTypeFormat) }
            : null;
    }

    /// <summary>
    /// Whether <paramref name="type"/> is what a declared query's method answers, on the session or in a batch, and what it
    /// answers in it; null when it has no result.
    /// </summary>
    private static bool IsAnswer(ITypeSymbol type, bool inBatch, out ITypeSymbol? answered) {
        answered = null;
        if (type is not INamedTypeSymbol named) return false;

        var name = named.ConstructedFrom.ToDisplayString();
        if (!named.IsGenericType)
            return inBatch
                ? name == BatchResultName
                : name is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask";

        if (inBatch
                ? name != BatchResultName + "<T>"
                : name is not ("System.Threading.Tasks.Task<TResult>" or "System.Threading.Tasks.ValueTask<TResult>"))
            return false;

        answered = named.TypeArguments[0];
        return true;
    }

    private static QueryAnswerModel? ReadQueryAnswerType(ITypeSymbol answer, IMethodSymbol method, TypeRules rules,
        string label, LocationInfo location, ImmutableArray<DiagnosticInfo>.Builder diagnostics, out string? problem) {
        problem = null;
        var display = answer.ToDisplayString();
        var cardinality = IsNullableAnswer(answer) ? QueryCardinality.OneOrNone : QueryCardinality.ExactlyOne;
        var element = answer;
        if (answer is INamedTypeSymbol { IsGenericType: true } list
            && list.ConstructedFrom.ToDisplayString() == "System.Collections.Generic.List<T>") {
            cardinality = QueryCardinality.All;
            element = list.TypeArguments[0];
        }

        // A row is never null: the element of a list of rows, and a row answered as one, is not nullable itself.
        var row = element is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } wrapped
            ? wrapped.TypeArguments[0]
            : element.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        var rowFqn = row.ToDisplayString(Fqn);

        if (row is INamedTypeSymbol named && IsSqlRecord(named)) {
            if (cardinality == QueryCardinality.All && IsAnnotatedNullable(element)) {
                problem = NullableRows(row);
                return null;
            }

            return new QueryAnswerModel(QueryAnswerShape.Record, cardinality, rowFqn, display) {
                Nullable = row.IsValueType && cardinality == QueryCardinality.OneOrNone
            };
        }

        // A single value: the types a parameter may have, mapped as a column of that type (FR-008).
        var ignored = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        var value = MapValue(element, "Value", "Value", "value", "Value", location, PropertyAttributes.None(), "",
            rules, ignored, allowArray: false, allowJson: false);
        if (value is not null && ignored.Count == 0)
            return new QueryAnswerModel(QueryAnswerShape.Value, cardinality, ValueTypeArgument(value), display) {
                Nullable = value.IsNullable,
                Value = value
            };

        if (cardinality == QueryCardinality.All && IsAnnotatedNullable(element)
            && row.TypeKind is TypeKind.Class or TypeKind.Struct && !IsCollection(row)) {
            problem = NullableRows(row);
            return null;
        }

        var plainRow = ReadPlainRow(row, method, rules, label, location, diagnostics);
        if (plainRow is null) return null;

        return new QueryAnswerModel(QueryAnswerShape.PlainRow, cardinality, rowFqn, display) {
            Nullable = row.IsValueType && cardinality == QueryCardinality.OneOrNone,
            Row = plainRow
        };
    }

    // Written nullable: T? of a reference type, or Nullable<T>. A type in code without nullable annotations is not.
    private static bool IsAnnotatedNullable(ITypeSymbol type) {
        return type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }
               || type.NullableAnnotation == NullableAnnotation.Annotated;
    }

    private static string NullableRows(ITypeSymbol row) {
        return "answers a list of rows of '" + row.ToDisplayString() + "' that may be null; a row is never null, answer List<"
               + row.ToDisplayString() + ">";
    }

    /// <summary>
    /// Whether an answer, or an element of one, may be null: a nullable value type, or a reference type annotated nullable
    /// or not annotated at all (FR-018).
    /// </summary>
    private static bool IsNullableAnswer(ITypeSymbol type) {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }) return true;

        return !type.IsValueType && type.NullableAnnotation != NullableAnnotation.NotAnnotated;
    }

    /// <summary>The type argument a value is read with: its type, nullable when NULL reads as null (FR-018).</summary>
    private static string ValueTypeArgument(ColumnModel value) {
        return value.IsNullable ? value.ValueTypeFqn + "?" : value.ValueTypeFqn;
    }

    private static bool IsCollection(ITypeSymbol type) {
        return type.SpecialType != SpecialType.System_String
               && type.AllInterfaces.Any(static i => i.SpecialType == SpecialType.System_Collections_IEnumerable);
    }

    /// <summary>
    /// A plain row type (FR-009 to FR-013): its one public constructor, or its parameterless one among several, and the
    /// public settable properties no parameter sets, each read as a single value from the column of its name or its
    /// name in snake_case. Null, reported as ELSQL076, when the type cannot be read so.
    /// </summary>
    private static PlainRowModel? ReadPlainRow(ITypeSymbol type, IMethodSymbol method, TypeRules rules, string label,
        LocationInfo location, ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        var display = type.ToDisplayString();

        void Refuse(string reason) {
            diagnostics.Add(DiagnosticInfo.Create(QueryRowTypeUnsupported, location, label, display, reason));
        }

        if (type is not INamedTypeSymbol named || named.TypeKind is not (TypeKind.Class or TypeKind.Struct)) {
            Refuse("is neither a [SqlRecord], a single value nor a class, record or struct to read a row into");
            return null;
        }

        if (named.IsAbstract) {
            Refuse("is abstract");
            return null;
        }

        if (named.IsTupleType) {
            Refuse("is a tuple; declare a record whose members name the columns");
            return null;
        }

        if (IsCollection(named)) {
            Refuse("is a collection; answer List<T> of a row type or a single value");
            return null;
        }

        var compilation = rules.Compilation;
        if (!compilation.IsSymbolAccessibleWithin(named, method.ContainingType)) {
            Refuse("is not accessible to the declared query");
            return null;
        }

        var constructors = named.InstanceConstructors.Where(static c => c.DeclaredAccessibility == Accessibility.Public).ToList();
        IMethodSymbol constructor;
        if (constructors.Count == 1) {
            constructor = constructors[0];
        }
        else if (constructors.FirstOrDefault(static c => c.Parameters.Length == 0) is { } parameterless) {
            constructor = parameterless;
        }
        else {
            Refuse(constructors.Count == 0
                ? "has no public constructor"
                : "has " + constructors.Count + " public constructors and none without parameters; keep one, or add a parameterless one");
            return null;
        }

        var members = new List<PlainMemberModel>();
        var failed = false;

        void Add(string name, ITypeSymbol memberType, bool isParameter) {
            var column = ToSnakeCase(name);
            var ignored = ImmutableArray.CreateBuilder<DiagnosticInfo>();
            var value = MapValue(memberType, name, name, column, name, location, PropertyAttributes.None(), "", rules,
                ignored, allowArray: false, allowJson: false);
            if (value is null || ignored.Count > 0) {
                failed = true;
                Refuse((isParameter ? "takes the constructor parameter '" : "has the property '") + name + "' of type '"
                                 + memberType.ToDisplayString() + "', which is not a single value: a scalar, an enum or a type with a SQL converter");
                return;
            }

            members.Add(new PlainMemberModel(name, column, ValueTypeArgument(value), isParameter, value.IsNullable, value));
        }

        foreach (var parameter in constructor.Parameters) Add(parameter.Name, parameter.Type, true);

        // The public properties a row assigns: settable or init, not static, not an indexer, not set by a parameter; a
        // property a derived type redeclares is read once.
        var seen = new HashSet<string>(constructor.Parameters.Select(static p => p.Name), StringComparer.OrdinalIgnoreCase);
        for (var current = named; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
                // The most derived property of a name decides, settable or not: one that hides a settable base property
                // with a get-only one is not assigned.
                if (!property.IsStatic && !property.IsIndexer && property.DeclaredAccessibility == Accessibility.Public
                    && seen.Add(property.Name) && property.SetMethod is { DeclaredAccessibility: Accessibility.Public })
                    Add(property.Name, property.Type, false);

        if (failed) return null;

        if (members.Count == 0) {
            Refuse("has no public constructor parameter or settable property to read a column into");
            return null;
        }

        // Two members a column's name would both match (FR-013): UserId and User_Id both read 'user_id'.
        for (var i = 0; i < members.Count; i++)
        for (var j = i + 1; j < members.Count; j++)
            if (MatchesMember(members[j].Name, members[i]) || MatchesMember(members[j].Column, members[i])) {
                Refuse("has the members '" + members[i].Name + "' and '" + members[j].Name + "', which one column's name would both match");
                return null;
            }

        return new PlainRowModel(members.ToImmutableArray().ToEquatableArray());
    }

    /// <summary>Whether a result column of <paramref name="name"/> is read into <paramref name="member"/> (FR-011).</summary>
    private static bool MatchesMember(string name, PlainMemberModel member) {
        return string.Equals(name, member.Name, StringComparison.OrdinalIgnoreCase)
               || string.Equals(name, member.Column, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Why the answer does not fit what the statement returns (FR-003 to FR-006), or null when it does: rows are read
    /// into any answer, the rows changed only into an int, and any statement may answer nothing.
    /// </summary>
    private static string? FitAnswer(QueryAnswerModel answer, LexedQuery lexed) {
        if (answer.Shape == QueryAnswerShape.None) return null;

        var verb = lexed.Verb ?? "statement";
        return lexed.Kind switch {
            QueryStatementKind.ReturnsRows => null,
            QueryStatementKind.ChangesRows when answer is { Shape: QueryAnswerShape.Value, Cardinality: QueryCardinality.ExactlyOne, ElementFqn: "int" } => null,
            QueryStatementKind.ChangesRows =>
                "its SQL is " + Article(verb) + " " + verb + " without RETURNING, which changes rows and returns none; answer int, "
                + "the rows changed, or " + answer.WithoutResult + ", or return the rows with RETURNING",
            _ => "its SQL is " + Article(verb) + " " + verb + ", which neither returns rows nor changes them; answer "
                 + answer.WithoutResult
        };

        static string Article(string word) {
            return word.Length > 0 && "AEIOU".IndexOf(char.ToUpperInvariant(word[0])) >= 0 ? "an" : "a";
        }
    }

    /// <summary>
    /// A type mapped as a column of it would be (scalar, enum, converted; no array, no JSON), or null when no column
    /// could hold it. The record diagnostics of the mapping are dropped: the method reports ELSQL070 instead.
    /// </summary>
    private static ColumnModel? ReadQueryValue(ITypeSymbol type, string name, TypeRules rules, LocationInfo location) {
        var ignored = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        var column = MapValue(type, name, name, name, name, location, PropertyAttributes.None(), "", rules, ignored,
            allowArray: false, allowJson: false);
        return ignored.Count > 0 ? null : column;
    }

    /// <summary>
    /// A parameter bound as one array value (spec 0102): a collection whose elements are values a column binds. Null
    /// when it is no such collection, with <paramref name="refusal"/> when it is one that cannot be bound.
    /// </summary>
    private static QueryArrayModel? ReadQueryArray(IParameterSymbol parameter, TypeRules rules, LocationInfo location,
        out string? refusal) {
        refusal = null;
        if (parameter.Type.ToDisplayString() == "Elarion.Sql.SqlArray") {
            refusal = "which does not name its element type; take the collection itself, which a declared query binds as "
                      + "one array";
            return null;
        }

        if (QueryArrayElement(parameter.Type) is not { } elementType) return null;

        var element = ReadQueryValue(elementType, parameter.Name, rules, location);
        if (element is null) {
            refusal = $"whose elements of type '{elementType.ToDisplayString()}' are not values a column binds: a "
                      + "scalar, an enum or a type with a SQL converter";
            return null;
        }

        // A provider binds byte[] as one binary value and char[] as text, never as an array of them, and infers no array
        // type for uint. The types only PostgreSQL has are no array column's elements either (spec 0017).
        var single = elementType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0]
            : elementType;
        if (element.ReadTypeFqn is "byte" or "char" or "uint"
            || (element.Kind == ColumnKind.Scalar && TryMapScalar(single) is null)) {
            refusal = element.ReadTypeFqn == "byte"
                ? "whose elements are bound as bytes, which make one binary value; take a byte[] for that, or widen the elements to short"
                : $"whose elements are bound as '{element.ReadTypeFqn.Replace("global::", "")}', which no array parameter holds";
            return null;
        }

        return new QueryArrayModel(element, elementType.ToDisplayString(PropertyTypeFormat),
            parameter.Type.NullableAnnotation != NullableAnnotation.NotAnnotated);
    }

    /// <summary>The element type of a collection an array parameter takes, or null for another type.</summary>
    private static ITypeSymbol? QueryArrayElement(ITypeSymbol type) {
        if (type is IArrayTypeSymbol { Rank: 1 } array) return array.ElementType;

        return type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } generic
               && generic.OriginalDefinition.ToDisplayString() is "System.Collections.Generic.List<T>"
                   or "System.Collections.Generic.IReadOnlyList<T>" or "System.Collections.Generic.IReadOnlyCollection<T>"
            ? generic.TypeArguments[0]
            : null;
    }

    /// <summary>
    /// The array parameters of <paramref name="sql"/> written as the list of an <c>IN</c> or as an item of it
    /// (<c>IN (@ids)</c>, <c>IN @ids</c>), where the database expects values of the element's type, each with whether it
    /// is a <c>NOT IN</c>. Only a placeholder standing alone is one: <c>IN (SELECT unnest(@ids))</c> is not.
    /// </summary>
    private static List<(string Name, bool Negated)> FindArraysInLists(string sql, ISet<string> arrays) {
        var found = new List<(string Name, bool Negated)>();
        if (arrays.Count == 0) return found;

        var tokens = TokenizeSql(sql);
        for (var t = 0; t + 1 < tokens.Count; t++) {
            if (!IsKeyword(tokens[t], "IN")) continue;

            var negated = t > 0 && IsKeyword(tokens[t - 1], "NOT");
            if (tokens[t + 1].Kind == SqlTokenKind.Placeholder) {
                Add(tokens[t + 1].Text, negated);
                continue;
            }

            if (tokens[t + 1].Kind != SqlTokenKind.Open) continue;

            var depth = 0;
            for (var i = t + 1; i < tokens.Count; i++) {
                if (tokens[i].Kind == SqlTokenKind.Open) depth++;
                else if (tokens[i].Kind == SqlTokenKind.Close && --depth == 0) break;
                else if (depth == 1 && tokens[i].Kind == SqlTokenKind.Placeholder && i + 1 < tokens.Count
                         && tokens[i - 1].Kind is SqlTokenKind.Open or SqlTokenKind.Comma
                         && tokens[i + 1].Kind is SqlTokenKind.Close or SqlTokenKind.Comma)
                    Add(tokens[i].Text, negated);
            }
        }

        return found;

        void Add(string name, bool negated) {
            if (arrays.Contains(name) && !found.Contains((name, negated))) found.Add((name, negated));
        }
    }

    /// <summary>A declared query's SQL, lexed: its placeholders, its positional text, or why it cannot be one.</summary>
    private sealed class LexedQuery {
        public List<string> Placeholders { get; } = [];

        public string PositionalText { get; set; } = "";

        public string CatalogText { get; set; } = "";

        public string? Problem { get; set; }

        // What the main statement returns (FR-001), and its verb as diagnostics name it.
        public QueryStatementKind Kind { get; set; } = QueryStatementKind.Neither;

        public string? Verb { get; set; }
    }

    /// <summary>
    /// Lexes <paramref name="sql"/> by PostgreSQL's rules for strings (<c>'…'</c>, <c>E'…'</c>), quoted names, dollar
    /// quotes and nested comments, the rules of the run-time rewrite (<c>SqlPositionalParameters</c>), whose tests run
    /// the same texts through both. A placeholder is <c>@name</c> not preceded by a name character; it becomes
    /// <c>$n</c>, numbered by the first appearance of its name, and <c>@p</c><i>n-1</i> in the catalog's text.
    /// <para>
    /// The same pass reads what the main statement returns (spec 0047, FR-001): its verb is its first keyword,
    /// parentheses before it being a parenthesised query, or after <c>WITH</c> the first verb outside the parentheses of
    /// the common table expressions (<c>WITH gone AS (DELETE … RETURNING …) SELECT …</c> returns rows). <c>SELECT</c>,
    /// <c>VALUES</c> and <c>TABLE</c> return rows; <c>INSERT</c>, <c>UPDATE</c>, <c>DELETE</c>, <c>MERGE</c> and
    /// <c>REPLACE</c> change rows, and return them with a <c>RETURNING</c> at the verb's own depth; any other verb does
    /// neither.
    /// </para>
    /// </summary>
    private static LexedQuery LexDeclaredQuery(string sql) {
        var lexed = new LexedQuery();
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        var builder = new StringBuilder(sql.Length);
        var catalog = new StringBuilder(sql.Length);
        var verbRead = false;
        var afterWith = false;
        var withDepth = 0;
        var verbDepth = 0;
        var depth = 0;

        void ReadWord(string word) {
            var keyword = word.ToUpperInvariant();
            if (verbRead) {
                // A RETURNING of the main statement, not of a subquery or a common table expression.
                if (lexed.Kind == QueryStatementKind.ChangesRows && depth == verbDepth && keyword == "RETURNING")
                    lexed.Kind = QueryStatementKind.ReturnsRows;
                return;
            }

            if (afterWith && depth > withDepth) return;

            if (keyword == "WITH" && !afterWith) {
                afterWith = true;
                withDepth = depth;
                return;
            }

            var changes = keyword is "INSERT" or "UPDATE" or "DELETE" or "MERGE" or "REPLACE";
            // After WITH, a name, AS, RECURSIVE or MATERIALIZED is not yet the verb.
            if (afterWith && !changes && keyword is not ("SELECT" or "VALUES" or "TABLE")) return;

            verbRead = true;
            verbDepth = depth;
            lexed.Verb = keyword;
            lexed.Kind = keyword is "SELECT" or "VALUES" or "TABLE" ? QueryStatementKind.ReturnsRows
                : changes ? QueryStatementKind.ChangesRows
                : QueryStatementKind.Neither;
        }

        var i = 0;
        while (i < sql.Length) {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            int end;
            if (c == '\'') {
                end = SkipQuotedSql(sql, i, '\'', i > 0 && sql[i - 1] is 'E' or 'e' && (i == 1 || !IsSqlNamePart(sql[i - 2])));
            }
            else if (c == '"') {
                end = SkipQuotedSql(sql, i, '"', false);
            }
            else if (c == '-' && next == '-') {
                end = sql.IndexOf('\n', i);
                if (end < 0) end = sql.Length;
            }
            else if (c == '/' && next == '*') {
                end = SkipSqlBlockComment(sql, i);
            }
            else if (c == '$' && SqlDollarTagEnd(sql, i) is var tagEnd and > 0) {
                var tag = sql.Substring(i, tagEnd - i + 1);
                var close = sql.IndexOf(tag, tagEnd + 1, StringComparison.Ordinal);
                end = close < 0 ? sql.Length : close + tag.Length;
            }
            else if (c == '$' && char.IsDigit(next) && (i == 0 || !IsSqlNamePart(sql[i - 1]))) {
                lexed.Problem = "numbers its own placeholders ('$" + next + "'); name each one '@name' after a parameter";
                return lexed;
            }
            else if (c == ';') {
                if (sql.Substring(i + 1).Trim().Length > 0) {
                    lexed.Problem = "holds more than one statement; declare one query per statement";
                    return lexed;
                }

                end = i + 1;
            }
            else if (char.IsLetter(c) || c == '_') {
                // A word: read whole, so a letter inside it is never taken for the start of another.
                end = i + 1;
                while (end < sql.Length && IsSqlNamePart(sql[end])) end++;
                if (i == 0 || !IsSqlNamePart(sql[i - 1])) ReadWord(sql.Substring(i, end - i));
            }
            else if (c == '(' || c == ')') {
                // A parenthesised query, the body of a common table expression, a subquery or an argument list.
                depth += c == '(' ? 1 : -1;
                end = i + 1;
            }
            else if (c == '@' && (char.IsLetter(next) || next == '_') && (i == 0 || !IsSqlNamePart(sql[i - 1]))) {
                end = i + 1;
                while (end < sql.Length && IsSqlNamePart(sql[end])) end++;
                var name = sql.Substring(i + 1, end - i - 1);
                if (!positions.TryGetValue(name, out var position)) {
                    position = lexed.Placeholders.Count;
                    positions.Add(name, position);
                    lexed.Placeholders.Add(name);
                }

                builder.Append('$').Append((position + 1).ToString(CultureInfo.InvariantCulture));
                catalog.Append("@p").Append(position.ToString(CultureInfo.InvariantCulture));
                i = end;
                continue;
            }
            else {
                end = i + 1;
            }

            builder.Append(sql, i, end - i);
            catalog.Append(sql, i, end - i);
            i = end;
        }

        lexed.PositionalText = builder.ToString();
        lexed.CatalogText = catalog.ToString();
        return lexed;
    }

    private static bool IsSqlNamePart(char c) {
        return char.IsLetterOrDigit(c) || c is '_' or '$';
    }

    private static int SkipQuotedSql(string sql, int start, char quote, bool backslash) {
        var i = start + 1;
        while (i < sql.Length) {
            var c = sql[i];
            if (backslash && c == '\\') {
                i += 2;
                continue;
            }

            if (c == quote) {
                if (i + 1 < sql.Length && sql[i + 1] == quote) {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return sql.Length;
    }

    private static int SkipSqlBlockComment(string sql, int start) {
        var depth = 0;
        var i = start;
        while (i < sql.Length - 1) {
            if (sql[i] == '/' && sql[i + 1] == '*') {
                depth++;
                i += 2;
            }
            else if (sql[i] == '*' && sql[i + 1] == '/') {
                depth--;
                i += 2;
                if (depth == 0) return i;
            }
            else {
                i++;
            }
        }

        return sql.Length;
    }

    // The index of the closing '$' of a dollar-quote tag ($$ or $tag$) that starts at start, or -1.
    private static int SqlDollarTagEnd(string sql, int start) {
        if (start > 0 && IsSqlNamePart(sql[start - 1])) return -1;

        var i = start + 1;
        if (i < sql.Length && sql[i] == '$') return i;
        if (i >= sql.Length || !(char.IsLetter(sql[i]) || sql[i] == '_')) return -1;

        while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
        return i < sql.Length && sql[i] == '$' ? i : -1;
    }

    private static void EmitDeclaredQuery(SourceProductionContext context, DeclaredQueryModel query) {
        var session = query.Parameters.First(static p => p.Role == QueryParameterRole.Session).Name;
        var cancellation = query.Parameters.FirstOrDefault(static p => p.Role == QueryParameterRole.Cancellation)?.Name
                           ?? "default";
        var builder = new StringBuilder();
        builder.AppendLine("""
                           // <auto-generated/>
                           #nullable enable
                           #pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.

                           """);
        if (query.Namespace.Length > 0) builder.AppendLine($"namespace {query.Namespace};").AppendLine();

        var indent = "";
        foreach (var type in query.Types) {
            builder.AppendLine($"{indent}partial {type.Keyword} {type.Name} {{");
            indent += "    ";
        }

        var signature = string.Join(", ", query.Parameters.Select(static p => (p.IsThis ? "this " : p.IsParams ? "params " : "") + p.TypeFqn + " " + Escape(p.Name)));
        var accessibility = query.Accessibility.Length > 0 ? query.Accessibility + " " : "";
        var body = query.Answer.InBatch
            ? BatchQueryBody(query, accessibility, signature, session)
            : query.Variants.Count > 0
                ? VariantQueryBody(query, accessibility, signature, session, cancellation)
                : QueryBody(query, accessibility, signature, session, cancellation);
        AppendRowNames(body, query);

        foreach (var line in body.ToString().TrimEnd().Split('\n'))
            builder.Append(line.Length > 0 ? indent : "").AppendLine(line.TrimEnd('\r'));

        for (var depth = query.Types.Count - 1; depth >= 0; depth--)
            builder.AppendLine(new string(' ', depth * 4) + "}");

        var hint = (query.Namespace.Length > 0 ? query.Namespace + "." : "")
                   + string.Join(".", query.Types.Select(static t => t.Name)) + "." + query.Name;
        // A file per method, its parameter types in the name: overloads of one name are separate declared queries.
        context.AddSource(Sanitize(hint) + "_" + ParameterTypesName(query) + ".SqlQuery.g.cs",
            SourceText.From(builder.ToString(), Encoding.UTF8));
    }

    /// <summary>The body of a declared query that runs as one text.</summary>
    private static StringBuilder QueryBody(DeclaredQueryModel query, string accessibility, string signature,
        string session, string cancellation) {
        var body = new StringBuilder();
        body.AppendLine($$"""
                          /// <summary>The declared query (ADR-0194), as its attribute writes it.</summary>
                          {{accessibility}}static async partial {{query.ReturnTypeFqn}} {{query.Name}}({{signature}}) {
                              const string __named = {{SourceLiterals.String(query.NamedText)}};
                              const string __positional = {{SourceLiterals.String(query.PositionalText)}};
                              var __connection = await {{Escape(session)}}.GetConnectionAsync({{cancellation}}).ConfigureAwait(false);{{RequireArrays(query)}}
                              var __wasClosed = await global::Elarion.Sql.SqlDeclaredQueries.OpenAsync(__connection, {{cancellation}}).ConfigureAwait(false);
                              try {
                                  var __command = global::Elarion.Sql.SqlDeclaredQueries.CreateCommand(
                                      __connection, {{Escape(session)}}, __named, __positional, out var __isPositional);
                                  await using (global::System.Threading.Tasks.TaskAsyncEnumerableExtensions.ConfigureAwait(__command, false)) {
                          """);
        if (query.Placeholders.Count > 0)
            body.AppendLine("            global::System.Data.Common.DbParameter __parameter;");

        // One parameter per placeholder name, in the order of first appearance: the order $n numbers them. Each binds
        // as a generated binder binds a column of its type; a text enum through the assembly's registered conversion,
        // since the generated text of an enum exists only for the enums a record maps.
        var index = 0;
        foreach (var placeholder in query.Placeholders) {
            var parameter = query.Parameters.First(p => p.Role == QueryParameterRole.Value && p.Name == placeholder);
            var value = QueryValue(query, parameter);
            body.AppendLine($$"""

                                      __parameter = __command.CreateParameter();
                                      if (!__isPositional) __parameter.ParameterName = {{SourceLiterals.String("@" + placeholder)}};
                              """);
            if (QueryParameterType(query, parameter, Escape(placeholder), "__npgsql" + index) is { } type)
                body.AppendLine("                " + type);
            body.AppendLine($"                __parameter.Value = {value};");
            body.AppendLine("                __command.Parameters.Add(__parameter);");
            index++;
        }

        var names = string.Join(", ", query.Placeholders.Select(static name => SourceLiterals.String(name)));
        body.AppendLine();
        body.AppendLine($"                global::Elarion.Sql.SqlDeclaredQueries.Notify(__command, __named, __isPositional, [{names}]);");
        body.AppendLine($$"""

                                      {{QueryReturn(query, cancellation)}}
                                  }
                              }
                              finally {
                                  if (__wasClosed) await __connection.CloseAsync().ConfigureAwait(false);
                              }
                          }
                          """);
        return body;
    }

    /// <summary>The statement that runs the command and answers what the method answers (spec 0047).</summary>
    private static string QueryReturn(DeclaredQueryModel query, string cancellation) {
        var answer = query.Answer;
        var call = answer.Shape is QueryAnswerShape.None or QueryAnswerShape.RowsChanged
            ? $"global::Elarion.Sql.SqlDeclaredQueries.ExecuteAsync(__command, {cancellation})"
            : QueryRead(query, "__command", cancellation);

        if (answer.Shape == QueryAnswerShape.None) return $"await {call}.ConfigureAwait(false);";

        // A value or a row answered as T is never null once read: the reader throws for no row and for NULL. One answered
        // as T? may be; so may one whose type has no nullable annotations, which the method declares without '?'.
        return answer.Cardinality != QueryCardinality.All && answer.Shape is not QueryAnswerShape.RowsChanged
            ? $"return (await {call}.ConfigureAwait(false))!;"
            : $"return await {call}.ConfigureAwait(false);";
    }

    /// <summary>
    /// The call that reads the answer (spec 0047) from <paramref name="source"/>: the command of a query on the session, or
    /// the reader of a batch.
    /// </summary>
    private static string QueryRead(DeclaredQueryModel query, string source, string cancellation) {
        const string queries = "global::Elarion.Sql.SqlDeclaredQueries.";
        var answer = query.Answer;
        var element = answer.ElementFqn;
        var orDefault = answer.Cardinality == QueryCardinality.OneOrNone ? "true" : "false";
        return answer.Shape switch {
            QueryAnswerShape.Record => answer.Cardinality switch {
                QueryCardinality.All => $"{queries}ReadAllAsync<{element}>({source}, {cancellation})",
                QueryCardinality.ExactlyOne => $"{queries}ReadOneAsync<{element}>({source}, {cancellation})",
                _ when answer.Nullable => $"{queries}ReadOneOrNullAsync<{element}>({source}, {cancellation})",
                _ => $"{queries}ReadSingleOrDefaultAsync<{element}>({source}, {cancellation})"
            },
            QueryAnswerShape.Value => answer.Cardinality == QueryCardinality.All
                ? $"{queries}ReadValuesAsync<{element}>({source}, {(answer.Nullable ? "true" : "false")}, {cancellation})"
                : $"{queries}ReadValueAsync<{element}>({source}, {orDefault}, {cancellation})",
            _ => PlainRowCall(query, source, cancellation)
        };
    }

    /// <summary>
    /// The call that reads a plain row type (FR-010 to FR-012): a static reader that builds one row from the ordinals of its
    /// members' columns, which the helper resolves by name once per result.
    /// </summary>
    private static string PlainRowCall(DeclaredQueryModel query, string source, string cancellation) {
        var answer = query.Answer;
        var members = answer.Row!.Members;
        var read = new List<string>();
        var initialized = new List<string>();
        for (var i = 0; i < members.Count; i++) {
            var member = members[i];
            var value = $"global::Elarion.Sql.SqlDeclaredQueries.ReadColumn<{member.TypeFqn}>(__reader, __ordinals[{i}], "
                        + (member.Nullable ? "true" : "false") + ")";
            if (member.IsParameter) read.Add(value);
            else initialized.Add(Escape(member.Name) + " = " + value);
        }

        var construct = new StringBuilder("new ").Append(answer.ElementFqn).Append('(').Append(string.Join(", ", read)).Append(')');
        if (initialized.Count > 0) construct.Append(" { ").Append(string.Join(", ", initialized)).Append(" }");

        // A struct answered as T? is read as Nullable<T>, whose default is null.
        var row = answer.Nullable ? answer.ElementFqn + "?" : answer.ElementFqn;
        var reader = $"static (__reader, __ordinals) => ({row}){construct}";
        var names = RowNamesField(query);
        return answer.Cardinality == QueryCardinality.All
            ? $"global::Elarion.Sql.SqlDeclaredQueries.ReadRowsAsync<{row}>({source}, {reader}, {names}Members, {names}Columns, {cancellation})"
            : $"global::Elarion.Sql.SqlDeclaredQueries.ReadRowAsync<{row}>({source}, {reader}, {names}Members, {names}Columns, "
              + $"{(answer.Cardinality == QueryCardinality.OneOrNone ? "true" : "false")}, {cancellation})";
    }

    // The fields holding a plain row type's member names and their snake_case: one pair per declared query, named after
    // the method and its parameter types, since its type may declare several and overload one name.
    private static string RowNamesField(DeclaredQueryModel query) {
        return "__" + query.Name + "_" + ParameterTypesName(query);
    }

    // The parameter types as one identifier, which tells overloads of one name apart.
    private static string ParameterTypesName(DeclaredQueryModel query) {
        return Sanitize(string.Join("_", query.Parameters.Select(static p =>
            p.TypeFqn.Replace("global::", "").Replace("?", "Nullable").Replace("[]", "Array"))));
    }

    /// <summary>The fields <see cref="PlainRowCall"/> names, beside the method.</summary>
    private static void AppendRowNames(StringBuilder body, DeclaredQueryModel query) {
        if (query.Answer.Row is not { } row) return;

        var names = RowNamesField(query);
        body.AppendLine();
        body.AppendLine($"private static readonly string[] {names}Members = [{string.Join(", ", row.Members.Select(static m => SourceLiterals.String(m.Name)))}];");
        body.AppendLine($"private static readonly string[] {names}Columns = [{string.Join(", ", row.Members.Select(static m => SourceLiterals.String(m.Column)))}];");
    }

    /// <summary>The value a parameter binds, as an interpolated statement binds it.</summary>
    private static string QueryValue(DeclaredQueryModel query, QueryParameterModel parameter) {
        if (parameter.Array is { } array) return ArrayParameterValue(array, parameter.Name);

        return parameter.Column!.Kind == ColumnKind.EnumText
            ? $"(object?)global::Elarion.Sql.SqlValueConversions.ToProvider<{parameter.TypeFqn}>({Escape(parameter.Name)}) ?? global::System.DBNull.Value"
            : BindExpression(parameter.Column, Escape(parameter.Name));
    }

    /// <summary>
    /// The array an array parameter binds (spec 0102): each element as a column of its type binds, a null element as
    /// NULL. A <c>T[]</c> whose elements need no conversion is bound by reference, like <c>SqlArray.Of</c> does.
    /// </summary>
    private static string ArrayParameterValue(QueryArrayModel array, string name) {
        const string queries = "global::Elarion.Sql.SqlDeclaredQueries.";
        var element = array.Element;
        var value = array.IsNullable
            ? Escape(name)
            : $"{Escape(name)} ?? throw new global::System.ArgumentNullException({SourceLiterals.String(name)})";
        var convert = ToProvider(element, element is { IsNullable: true, IsValueType: true } ? "__element.Value" : "__element");
        if (ToProvider(element, "__element") == "__element") return $"{queries}ArrayValue<{array.ElementFqn}>({value})";

        var provider = element.IsNullable ? element.ReadTypeFqn + "?" : element.ReadTypeFqn;
        if (element.IsNullable) convert = $"__element is null ? ({provider})null : {convert}";
        return $"{queries}ArrayValue<{array.ElementFqn}, {provider}>({value}, static __element => {convert})";
    }

    /// <summary>The statement that sets the type a parameter needs beyond its value, or null when it needs none.</summary>
    private static string? QueryParameterType(DeclaredQueryModel query, QueryParameterModel parameter, string value, string npgsql) {
        if (parameter.Array is { } array) {
            // A null collection is sent as a null of its array type, so that one prepared statement serves both. Only
            // Npgsql's own parameter names an array type; an assembly that does not know Npgsql sends it untyped, and a
            // statement that tests it before any use that gives it a type casts it ('@ids::uuid[] IS NULL').
            return array.IsNullable && query.Provider == SqlProviderKind.Npgsql && NullNpgsqlDbType(array.Element) is { } elementType
                ? $"if ({value} is null && __parameter is global::Npgsql.NpgsqlParameter {npgsql}) {npgsql}.NpgsqlDbType = "
                  + $"global::NpgsqlTypes.NpgsqlDbType.Array | global::NpgsqlTypes.NpgsqlDbType.{elementType};"
                : null;
        }

        var column = parameter.Column!;
        if (NpgsqlParameterType(column, query.Provider, npgsql) is { } assignment)
            return $"if (__parameter is global::Npgsql.NpgsqlParameter {npgsql}) {assignment}";

        return NullDbType(column) is { } dbType
            ? $"if ({value} is null) __parameter.DbType = global::System.Data.DbType.{dbType};"
            : null;
    }

    /// <summary>
    /// The <c>NpgsqlDbType</c> Npgsql infers for a value of the element's provider type, or null where it depends on the
    /// value (a <see cref="System.DateTime"/>'s kind).
    /// </summary>
    private static string? NullNpgsqlDbType(ColumnModel element) {
        return element.ReadTypeFqn switch {
            "global::System.Guid" => "Uuid",
            "string" => "Text",
            "int" => "Integer",
            "long" => "Bigint",
            "short" => "Smallint",
            "bool" => "Boolean",
            "decimal" => "Numeric",
            "double" => "Double",
            "float" => "Real",
            "global::System.DateTimeOffset" => "TimestampTz",
            "global::System.DateOnly" => "Date",
            "global::System.TimeOnly" => "Time",
            "global::System.TimeSpan" => "Interval",
            "byte[]" => "Bytea",
            _ => null
        };
    }

    /// <summary>
    /// The line that refuses a provider without array parameters, before the connection is opened; empty when the query
    /// has none. It stands at the end of the line that gets the connection.
    /// </summary>
    private static string RequireArrays(DeclaredQueryModel query) {
        return ArrayRequirement(query) is { } requirement ? "\n    " + requirement : "";
    }

    private static string? ArrayRequirement(DeclaredQueryModel query) {
        var array = query.Parameters.FirstOrDefault(static p => p.Array is not null);
        return array is null
            ? null
            : "global::Elarion.Sql.SqlDeclaredQueries.RequireArrayParameters(__connection, "
              + $"{SourceLiterals.String(query.Label)}, {SourceLiterals.String(array.Name)});";
    }

    /// <summary>
    /// The body of a declared query with optional filters (spec 0044). Each value is computed once, as it is bound; the
    /// mask of those that are not null picks the variant's texts from constants, and the variant binds its own
    /// placeholders in its own order through a static binder per parameter. Nothing is built or parsed per call.
    /// </summary>
    private static StringBuilder VariantQueryBody(DeclaredQueryModel query, string accessibility, string signature,
        string session, string cancellation) {
        var values = query.Parameters.Where(static p => p.Role == QueryParameterRole.Value).ToList();
        var body = new StringBuilder();
        var arguments = string.Join("", values.Select(static p => ", " + Escape(p.Name)));
        var parameters = string.Join("", values.Select(static p => ", " + p.TypeFqn + " " + Escape(p.Name)));

        // The async method holds only what the one-text body holds across its awaits; choosing the variant and binding
        // run in a synchronous local function, so the values, the mask and the texts are not stored in its state machine.
        body.AppendLine($$"""
                          /// <summary>The declared query (ADR-0194), run as the query variant its values choose (spec 0044).</summary>
                          {{accessibility}}static async partial {{query.ReturnTypeFqn}} {{query.Name}}({{signature}}) {
                              var __connection = await {{Escape(session)}}.GetConnectionAsync({{cancellation}}).ConfigureAwait(false);{{RequireArrays(query)}}
                              var __wasClosed = await global::Elarion.Sql.SqlDeclaredQueries.OpenAsync(__connection, {{cancellation}}).ConfigureAwait(false);
                              try {
                                  var __command = __Command(__connection, {{Escape(session)}}{{arguments}});
                                  await using (global::System.Threading.Tasks.TaskAsyncEnumerableExtensions.ConfigureAwait(__command, false)) {
                                      {{QueryReturn(query, cancellation)}}
                                  }
                              }
                              finally {
                                  if (__wasClosed) await __connection.CloseAsync().ConfigureAwait(false);
                              }

                              static global::System.Data.Common.DbCommand __Command(global::System.Data.Common.DbConnection __connection, global::Elarion.Sql.ISqlStatementSession __session{{parameters}}) {
                          """);
        AppendQueryValues(body, query, values, "        ");
        AppendVariantTexts(body, query, values, "        ");
        AppendCommand(body, query, values, "__session, ", "        ");
        body.AppendLine("    }");

        AppendBinders(body, query, values);
        body.AppendLine("}");
        return body;
    }

    /// <summary>The value of each parameter, computed once.</summary>
    private static void AppendQueryValues(StringBuilder body, DeclaredQueryModel query, List<QueryParameterModel> values,
        string indent) {
        for (var i = 0; i < values.Count; i++)
            body.AppendLine($"{indent}object? __value{i} = {QueryValue(query, values[i])};");
    }

    /// <summary>The variant the values choose, and its text in both forms.</summary>
    private static void AppendVariantTexts(StringBuilder body, DeclaredQueryModel query, List<QueryParameterModel> values,
        string indent) {
        var bits = query.Guards.Select((guard, bit) =>
            $"(__value{values.FindIndex(v => v.Name == guard)} is null or global::System.DBNull ? 0 : {1 << bit})");
        body.AppendLine($"{indent}var __variant = {string.Join(" | ", bits)};");
        foreach (var (local, text) in new[] { ("__named", 0), ("__positional", 1) }) {
            body.AppendLine($"{indent}var {local} = __variant switch {{");
            for (var v = 0; v < query.Variants.Count; v++) {
                var variant = query.Variants[v];
                var literal = SourceLiterals.String(text == 0 ? variant.NamedText : variant.PositionalText);
                var label = v == query.Variants.Count - 1 ? "_" : variant.Mask.ToString(CultureInfo.InvariantCulture);
                body.AppendLine($"{indent}    {label} => {literal},");
            }

            body.AppendLine($"{indent}}};");
        }
    }

    /// <summary>
    /// Creates the command, binds the values its text names and returns it. The command is disposed when binding, or a
    /// listener, throws. <paramref name="session"/> is the argument that sets the session's transaction, empty in a batch.
    /// </summary>
    private static void AppendCommand(StringBuilder body, DeclaredQueryModel query, List<QueryParameterModel> values,
        string session, string indent) {
        body.AppendLine($"{indent}var __command = global::Elarion.Sql.SqlDeclaredQueries.CreateCommand(");
        body.AppendLine($"{indent}    __connection, {session}__named, __positional, out var __isPositional);");
        body.AppendLine($"{indent}try {{");
        if (query.Variants.Count == 0) {
            AppendBindings(body, query.Placeholders, values, indent + "    ");
        }
        else {
            body.AppendLine($"{indent}    switch (__variant) {{");
            foreach (var variant in query.Variants) {
                body.AppendLine($"{indent}        case {variant.Mask.ToString(CultureInfo.InvariantCulture)}:");
                AppendBindings(body, variant.Placeholders, values, indent + "            ");
                body.AppendLine($"{indent}            break;");
            }

            body.AppendLine($"{indent}    }}");
        }

        body.AppendLine();
        body.AppendLine($"{indent}    return __command;");
        body.AppendLine($"{indent}}}");
        body.AppendLine($"{indent}catch {{");
        body.AppendLine($"{indent}    __command.Dispose();");
        body.AppendLine($"{indent}    throw;");
        body.AppendLine($"{indent}}}");
    }

    /// <summary>Binds the placeholders of one text in its order, and shows the command to the listeners.</summary>
    private static void AppendBindings(StringBuilder body, EquatableArray<string> placeholders,
        List<QueryParameterModel> values, string indent) {
        foreach (var placeholder in placeholders) {
            var i = values.FindIndex(v => v.Name == placeholder);
            body.AppendLine($"{indent}__command.Parameters.Add(__Bind{i}(__command, __isPositional, {Escape(placeholder)}, __value{i}));");
        }

        var names = string.Join(", ", placeholders.Select(static name => SourceLiterals.String(name)));
        body.AppendLine($"{indent}global::Elarion.Sql.SqlDeclaredQueries.Notify(__command, __named, __isPositional, [{names}]);");
    }

    /// <summary>A binder per parameter, as the one-text body binds each placeholder.</summary>
    private static void AppendBinders(StringBuilder body, DeclaredQueryModel query, List<QueryParameterModel> values) {
        for (var i = 0; i < values.Count; i++) {
            var parameter = values[i];
            body.AppendLine();
            body.AppendLine($$"""
                                  static global::System.Data.Common.DbParameter __Bind{{i}}(global::System.Data.Common.DbCommand __into, bool __byPosition, {{parameter.TypeFqn}} __typed, object? __value) {
                                      var __parameter = __into.CreateParameter();
                                      if (!__byPosition) __parameter.ParameterName = {{SourceLiterals.String("@" + parameter.Name)}};
                              """);
            if (QueryParameterType(query, parameter, "__typed", "__npgsql") is { } type)
                body.AppendLine("        " + type);
            body.AppendLine("""
                                    __parameter.Value = __value;
                                    return __parameter;
                                }
                            """);
        }
    }

    private static string Escape(string identifier) {
        return SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None ? "@" + identifier : identifier;
    }
}
