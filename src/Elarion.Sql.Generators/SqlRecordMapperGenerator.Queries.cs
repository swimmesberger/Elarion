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
/// with the conversion an interpolated statement applies, and reads the rows by the record's mapping. A declared query
/// is a fixed-text statement for the descriptions and their checks (ADR-0159) and for the tenant check (ADR-0190).
/// </summary>
public sealed partial class SqlRecordMapperGenerator {
    private const string SqlQueryAttributeName = "Elarion.Sql.SqlQueryAttribute";
    private const string StatementSessionName = "Elarion.Sql.ISqlStatementSession";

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

    private static readonly DiagnosticDescriptor QueryCountReadsRows = new(
        "ELSQL074",
        "A declared query answers the rows changed and its SQL reads rows",
        "The declared query '{0}' answers int, the number of rows a statement changes, and its SQL is a {1} that reads "
        + "rows, which changes none; answer List<T> or T? of a [SqlRecord], or read one value with ExecuteScalarAsync<T>",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private enum QueryResultKind {
        List,
        Single,
        Count
    }

    private enum QueryParameterRole {
        Session,
        Value,
        Cancellation
    }

    /// <summary>A type around the method, as its partial declaration is written: <c>partial class Name&lt;T&gt;</c>.</summary>
    private sealed record QueryTypeModel(string Keyword, string Name);

    /// <summary>A parameter of the method, and what a value parameter binds as.</summary>
    private sealed record QueryParameterModel(string Name, string TypeFqn, QueryParameterRole Role, bool IsThis) {
        // A value parameter, mapped as a column of its type is: what it binds as, and the type it is sent with.
        public ColumnModel? Column { get; init; }
    }

    /// <summary>The method of a declared query, its SQL in both forms, and what is wrong with it.</summary>
    private sealed record DeclaredQueryModel(
        string Namespace,
        EquatableArray<QueryTypeModel> Types,
        string Accessibility,
        string Name,
        string ReturnTypeFqn,
        QueryResultKind Result,
        bool IsValueTask,
        string? RecordFqn,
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

        // The parameters an optional filter tests, in the method's order: bit i of a variant's mask is the i-th
        // (spec 0044). Empty when the query runs as one text.
        public EquatableArray<string> Guards { get; init; } = EquatableArray<string>.Empty;

        public EquatableArray<QueryVariantModel> Variants { get; init; } = EquatableArray<QueryVariantModel>.Empty;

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
                Result == QueryResultKind.Count ? null : RecordFqn, "", "", Location) {
                ReaderNamespace = ReaderNamespace,
                AcrossTenants = AcrossTenants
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

        // The answer: a list of a record, one record or null, or the rows changed.
        var (result, isValueTask, record) = ReadQueryResult(method.ReturnType, out var resultProblem);
        if (resultProblem is not null) Unsupported(resultProblem);

        // The parameters: the session first, the cancellation token last, one value each in between.
        var rules = TypeRules.Read(ctx.SemanticModel.Compilation);
        var parameters = new List<QueryParameterModel>();
        for (var i = 0; i < method.Parameters.Length; i++) {
            var parameter = method.Parameters[i];
            var typeFqn = parameter.Type.ToDisplayString(PropertyTypeFormat);
            if (parameter.RefKind != RefKind.None) Unsupported($"takes '{parameter.Name}' by reference");

            if (i == 0) {
                if (!IsStatementSession(parameter.Type))
                    Unsupported("must take the session (ISqlStatementSession) as its first parameter");
                parameters.Add(new QueryParameterModel(parameter.Name, typeFqn, QueryParameterRole.Session, method.IsExtensionMethod));
                continue;
            }

            if (i == method.Parameters.Length - 1 && parameter.Type.ToDisplayString() == "System.Threading.CancellationToken") {
                parameters.Add(new QueryParameterModel(parameter.Name, typeFqn, QueryParameterRole.Cancellation, false));
                continue;
            }

            var column = ReadQueryValue(parameter, rules, location);
            if (column is null)
                Unsupported($"takes '{parameter.Name}' of type '{parameter.Type.ToDisplayString()}', which is not one value "
                            + "a column binds: a scalar, an enum or a type with a SQL converter");
            parameters.Add(new QueryParameterModel(parameter.Name, typeFqn, QueryParameterRole.Value, false) {
                Column = column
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
        }

        // An int counts the rows the statement changes; a statement that reads rows changes none, and the provider answers
        // -1 for it. That is never the answer meant, so it is an error, not a run-time surprise (ADR-0196).
        if (result == QueryResultKind.Count && resultProblem is null && lexed is { Problem: null, RowReadingVerb: { } verb })
            diagnostics.Add(DiagnosticInfo.Create(QueryCountReadsRows, location, label, verb));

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
            result,
            isValueTask,
            record,
            parameters.ToImmutableArray().ToEquatableArray(),
            sql ?? "",
            lexed?.PositionalText ?? "",
            lexed?.CatalogText ?? "",
            (lexed?.Placeholders ?? []).ToImmutableArray().ToEquatableArray(),
            diagnostics.ToImmutable().ToEquatableArray(),
            location) {
            ReaderNamespace = enclosing is { IsGlobalNamespace: false } ? enclosing.ToDisplayString() : "",
            AcrossTenants = SuppressesTenantCheck(method),
            Provider = rules.Provider,
            Guards = guards,
            Variants = variants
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

    /// <summary>What the method answers: <c>Task</c> or <c>ValueTask</c> of a list of a record, a record or an int.</summary>
    private static (QueryResultKind Result, bool IsValueTask, string? Record) ReadQueryResult(ITypeSymbol returnType,
        out string? problem) {
        problem = null;
        const string supported = "must answer Task or ValueTask of List<T>, T? or int, where T is a [SqlRecord]";
        if (returnType is not INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } task
            || task.ConstructedFrom.ToDisplayString() is not ("System.Threading.Tasks.Task<TResult>"
                or "System.Threading.Tasks.ValueTask<TResult>")) {
            problem = supported;
            return (QueryResultKind.List, false, null);
        }

        var isValueTask = task.ConstructedFrom.Name == "ValueTask";
        var answer = task.TypeArguments[0];
        if (answer.SpecialType == SpecialType.System_Int32) return (QueryResultKind.Count, isValueTask, null);

        if (answer is INamedTypeSymbol { IsGenericType: true } list
            && list.ConstructedFrom.ToDisplayString() == "System.Collections.Generic.List<T>") {
            if (list.TypeArguments[0] is INamedTypeSymbol element && IsSqlRecord(element))
                return (QueryResultKind.List, isValueTask, element.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                    .ToDisplayString(Fqn));

            problem = supported;
            return (QueryResultKind.List, isValueTask, null);
        }

        if (answer is INamedTypeSymbol single && IsSqlRecord(single)) {
            if (single.IsValueType) {
                problem = "answers one row of a struct record, which cannot be null; answer a List<T> instead";
                return (QueryResultKind.Single, isValueTask, null);
            }

            return (QueryResultKind.Single, isValueTask,
                single.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(Fqn));
        }

        problem = supported;
        return (QueryResultKind.List, isValueTask, null);
    }

    /// <summary>
    /// A parameter mapped as a column of its type would be (scalar, enum, converted; no array, no JSON), or null when no
    /// column could hold it. The record diagnostics of the mapping are dropped: the method reports ELSQL070 instead.
    /// </summary>
    private static ColumnModel? ReadQueryValue(IParameterSymbol parameter, TypeRules rules, LocationInfo location) {
        var ignored = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        var column = MapValue(parameter.Type, parameter.Name, parameter.Name, parameter.Name, parameter.Name, location,
            PropertyAttributes.None(), "", rules, ignored, allowArray: false, allowJson: false);
        return ignored.Count > 0 ? null : column;
    }

    /// <summary>A declared query's SQL, lexed: its placeholders, its positional text, or why it cannot be one.</summary>
    private sealed class LexedQuery {
        public List<string> Placeholders { get; } = [];

        public string PositionalText { get; set; } = "";

        public string CatalogText { get; set; } = "";

        public string? Problem { get; set; }

        // SELECT, VALUES or TABLE when the main statement reads rows, else null (ELSQL074).
        public string? RowReadingVerb { get; set; }
    }

    /// <summary>
    /// Lexes <paramref name="sql"/> by PostgreSQL's rules for strings (<c>'…'</c>, <c>E'…'</c>), quoted names, dollar
    /// quotes and nested comments, the rules of the run-time rewrite (<c>SqlPositionalParameters</c>), whose tests run
    /// the same texts through both. A placeholder is <c>@name</c> not preceded by a name character; it becomes
    /// <c>$n</c>, numbered by the first appearance of its name, and <c>@p</c><i>n-1</i> in the catalog's text.
    /// <para>
    /// The same pass reads the main statement's verb: its first keyword, parentheses before it being a parenthesised
    /// query, or after <c>WITH</c> the first verb outside the parentheses of the common table expressions
    /// (<c>WITH gone AS (DELETE … RETURNING …) SELECT …</c> reads rows). <c>SELECT</c>, <c>VALUES</c> and <c>TABLE</c>
    /// read rows; any other verb, one that changes rows among them, does not.
    /// </para>
    /// </summary>
    private static LexedQuery LexDeclaredQuery(string sql) {
        var lexed = new LexedQuery();
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        var builder = new StringBuilder(sql.Length);
        var catalog = new StringBuilder(sql.Length);
        var verbRead = false;
        var afterWith = false;
        var depth = 0;

        void ReadVerb(string word) {
            if (afterWith && depth > 0) return;

            var keyword = word.ToUpperInvariant();
            if (keyword is "SELECT" or "VALUES" or "TABLE") {
                lexed.RowReadingVerb = keyword;
                verbRead = true;
            }
            else if (keyword == "WITH" && !afterWith) {
                afterWith = true;
            }
            // After WITH, a name, AS or MATERIALIZED is not yet the verb; a verb that changes rows ends the reading.
            else if (!afterWith || keyword is "INSERT" or "UPDATE" or "DELETE" or "MERGE" or "REPLACE") {
                verbRead = true;
            }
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
                if (!verbRead && (i == 0 || !IsSqlNamePart(sql[i - 1]))) ReadVerb(sql.Substring(i, end - i));
            }
            else if (c == '(' || c == ')') {
                // Before the first keyword, a parenthesised query; after WITH, the body of a common table expression.
                if (afterWith) depth += c == '(' ? 1 : -1;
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

        var signature = string.Join(", ", query.Parameters.Select(static p => (p.IsThis ? "this " : "") + p.TypeFqn + " " + Escape(p.Name)));
        var accessibility = query.Accessibility.Length > 0 ? query.Accessibility + " " : "";
        var body = query.Variants.Count > 0
            ? VariantQueryBody(query, accessibility, signature, session, cancellation)
            : QueryBody(query, accessibility, signature, session, cancellation);

        foreach (var line in body.ToString().TrimEnd().Split('\n'))
            builder.Append(line.Length > 0 ? indent : "").AppendLine(line.TrimEnd('\r'));

        for (var depth = query.Types.Count - 1; depth >= 0; depth--)
            builder.AppendLine(new string(' ', depth * 4) + "}");

        var hint = (query.Namespace.Length > 0 ? query.Namespace + "." : "")
                   + string.Join(".", query.Types.Select(static t => t.Name)) + "." + query.Name;
        context.AddSource(Sanitize(hint) + ".SqlQuery.g.cs", SourceText.From(builder.ToString(), Encoding.UTF8));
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
                              var __connection = await {{Escape(session)}}.GetConnectionAsync({{cancellation}}).ConfigureAwait(false);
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
            var column = parameter.Column!;
            var value = QueryValue(query, parameter);
            body.AppendLine($$"""

                                      __parameter = __command.CreateParameter();
                                      if (!__isPositional) __parameter.ParameterName = {{SourceLiterals.String("@" + placeholder)}};
                              """);
            if (NpgsqlParameterType(column, query.Provider, "__npgsql" + index) is { } assignment)
                body.AppendLine($"                if (__parameter is global::Npgsql.NpgsqlParameter __npgsql{index}) {assignment}");
            else if (NullDbType(column) is { } dbType)
                body.AppendLine($"                if ({Escape(placeholder)} is null) __parameter.DbType = global::System.Data.DbType.{dbType};");
            body.AppendLine($"                __parameter.Value = {value};");
            body.AppendLine("                __command.Parameters.Add(__parameter);");
            index++;
        }

        var names = string.Join(", ", query.Placeholders.Select(static name => SourceLiterals.String(name)));
        body.AppendLine();
        body.AppendLine($"                global::Elarion.Sql.SqlDeclaredQueries.Notify(__command, __named, __isPositional, [{names}]);");
        body.AppendLine($$"""

                                      return await {{QueryRun(query, cancellation)}}.ConfigureAwait(false);
                                  }
                              }
                              finally {
                                  if (__wasClosed) await __connection.CloseAsync().ConfigureAwait(false);
                              }
                          }
                          """);
        return body;
    }

    /// <summary>The call that runs the command and answers what the method answers.</summary>
    private static string QueryRun(DeclaredQueryModel query, string cancellation) {
        return query.Result switch {
            QueryResultKind.List => $"global::Elarion.Sql.SqlDeclaredQueries.ReadAllAsync<{query.RecordFqn}>(__command, {cancellation})",
            QueryResultKind.Single =>
                $"global::Elarion.Sql.SqlDeclaredQueries.ReadSingleOrDefaultAsync<{query.RecordFqn}>(__command, {cancellation})",
            _ => $"global::Elarion.Sql.SqlDeclaredQueries.ExecuteAsync(__command, {cancellation})"
        };
    }

    /// <summary>The value a parameter binds, as an interpolated statement binds it.</summary>
    private static string QueryValue(DeclaredQueryModel query, QueryParameterModel parameter) {
        return parameter.Column!.Kind == ColumnKind.EnumText
            ? $"(object?)global::Elarion.Sql.SqlValueConversions.ToProvider<{parameter.TypeFqn}>({Escape(parameter.Name)}) ?? global::System.DBNull.Value"
            : BindExpression(parameter.Column, Escape(parameter.Name));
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
                              var __connection = await {{Escape(session)}}.GetConnectionAsync({{cancellation}}).ConfigureAwait(false);
                              var __wasClosed = await global::Elarion.Sql.SqlDeclaredQueries.OpenAsync(__connection, {{cancellation}}).ConfigureAwait(false);
                              try {
                                  var __command = __Command(__connection, {{Escape(session)}}{{arguments}});
                                  await using (global::System.Threading.Tasks.TaskAsyncEnumerableExtensions.ConfigureAwait(__command, false)) {
                                      return await {{QueryRun(query, cancellation)}}.ConfigureAwait(false);
                                  }
                              }
                              finally {
                                  if (__wasClosed) await __connection.CloseAsync().ConfigureAwait(false);
                              }

                              static global::System.Data.Common.DbCommand __Command(global::System.Data.Common.DbConnection __connection, global::Elarion.Sql.ISqlStatementSession __session{{parameters}}) {
                          """);
        for (var i = 0; i < values.Count; i++)
            body.AppendLine($"        object? __value{i} = {QueryValue(query, values[i])};");

        var bits = query.Guards.Select((guard, bit) =>
            $"(__value{values.FindIndex(v => v.Name == guard)} is null or global::System.DBNull ? 0 : {1 << bit})");
        body.AppendLine($"        var __variant = {string.Join(" | ", bits)};");
        foreach (var (local, text) in new[] { ("__named", 0), ("__positional", 1) }) {
            body.AppendLine($"        var {local} = __variant switch {{");
            for (var v = 0; v < query.Variants.Count; v++) {
                var variant = query.Variants[v];
                var literal = SourceLiterals.String(text == 0 ? variant.NamedText : variant.PositionalText);
                var label = v == query.Variants.Count - 1 ? "_" : variant.Mask.ToString(CultureInfo.InvariantCulture);
                body.AppendLine($"            {label} => {literal},");
            }

            body.AppendLine("        };");
        }

        body.AppendLine("""
                                var __command = global::Elarion.Sql.SqlDeclaredQueries.CreateCommand(
                                    __connection, __session, __named, __positional, out var __isPositional);
                                try {
                                    switch (__variant) {
                        """);
        foreach (var variant in query.Variants) {
            body.AppendLine($"                case {variant.Mask.ToString(CultureInfo.InvariantCulture)}:");
            foreach (var placeholder in variant.Placeholders) {
                var i = values.FindIndex(v => v.Name == placeholder);
                body.AppendLine($"                    __command.Parameters.Add(__Bind{i}(__command, __isPositional, {Escape(placeholder)}, __value{i}));");
            }

            var names = string.Join(", ", variant.Placeholders.Select(static name => SourceLiterals.String(name)));
            body.AppendLine($"                    global::Elarion.Sql.SqlDeclaredQueries.Notify(__command, __named, __isPositional, [{names}]);");
            body.AppendLine("                    break;");
        }

        body.AppendLine("""
                                    }

                                    return __command;
                                }
                                catch {
                                    __command.Dispose();
                                    throw;
                                }
                            }
                        """);

        // A binder per parameter, as the one-text body binds each placeholder.
        for (var i = 0; i < values.Count; i++) {
            var parameter = values[i];
            var column = parameter.Column!;
            body.AppendLine();
            body.AppendLine($$"""
                                  static global::System.Data.Common.DbParameter __Bind{{i}}(global::System.Data.Common.DbCommand __into, bool __byPosition, {{parameter.TypeFqn}} __typed, object? __value) {
                                      var __parameter = __into.CreateParameter();
                                      if (!__byPosition) __parameter.ParameterName = {{SourceLiterals.String("@" + parameter.Name)}};
                              """);
            if (NpgsqlParameterType(column, query.Provider, "__npgsql") is { } assignment)
                body.AppendLine($"        if (__parameter is global::Npgsql.NpgsqlParameter __npgsql) {assignment}");
            else if (NullDbType(column) is { } dbType)
                body.AppendLine($"        if (__typed is null) __parameter.DbType = global::System.Data.DbType.{dbType};");
            body.AppendLine("""
                                    __parameter.Value = __value;
                                    return __parameter;
                                }
                            """);
        }

        body.AppendLine("}");
        return body;
    }

    private static string Escape(string identifier) {
        return SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None ? "@" + identifier : identifier;
    }
}
