using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Sql.Generators;

/// <summary>
/// Described statements (ADR-0159). A statement whose text the build knows is a <b>fixed-text statement</b>: an
/// interpolated string passed straight to a query or execute method of the SQL tier (the session's or a statement
/// batch's), made of literal text, values bound as parameters, and the generated <c>Table</c>, <c>Select</c> and column
/// tokens of a record. The generator registers those texts for <c>db snapshot</c>, which describes them on the throwaway
/// database and records the descriptions in the schema snapshot; the build then checks each statement and the record it
/// reads against its description. A statement composed at run time (a <c>SqlWhere</c>, a <c>SqlOrderBy</c>, a fragment
/// held in a variable) is not described. A paging call's statement is described as the derived-table read the call runs
/// it in (ADR-0168), and an insert from a query's as the insert around it (ADR-0250).
/// </summary>
public sealed partial class SqlRecordMapperGenerator {
    private const string HandlerName = "Elarion.Sql.SqlInterpolatedStringHandler";

    private static readonly DiagnosticDescriptor StatementRefused = new(
        "ELSQL037",
        "The database refuses the statement",
        "The database the schema snapshot was written from refuses this statement: {0} {1}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ResultColumnMissing = new(
        "ELSQL038",
        "The statement's result has no column for a property",
        "Property '{0}.{1}' maps the column '{2}', which the statement's result does not have; select the column, or name "
        + "an expression 'AS {2}'",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ResultColumnTypeMismatch = new(
        "ELSQL039",
        "A result column's type does not match the property",
        "Property '{0}.{1}' of type '{2}' reads the result column '{3}' of type '{4}', which does not hold that type",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor ResultColumnNullable = new(
        "ELSQL040",
        "A result column can be NULL and the property cannot",
        "Property '{0}.{1}' is not nullable, and the result column '{2}' reads '{3}.{4}', which allows NULL; make the "
        + "property nullable, or select an expression for it (COALESCE)",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor StatementNotDescribed = new(
        "ELSQL041",
        "The statement is not described in the schema snapshot",
        "The statement is not described in the schema snapshot, so the build cannot check it; run 'db snapshot' to "
        + "describe it",
        "Elarion.Sql",
        DiagnosticSeverity.Warning,
        true);

    // The query and execute methods of the SQL tier whose interpolated statement is described, and their types.
    private static readonly string[] ExecuteMethodNames = [
        "QueryAsync", "QueryFirstOrDefaultAsync", "QuerySingleOrDefaultAsync", "QueryUnbufferedAsync", "ExecuteAsync",
        "QueryValueAsync", "QueryValueOrDefaultAsync", "QueryValuesAsync", PageOffsetMethod, PageKeysetMethod, PageCountMethod,
        "QueryBatchesAsync", InsertFromMethod, InsertMissingFromMethod, UpsertFromMethod, InsertFromReturningMethod,
        // A statement batch's (spec 0103): the session's names without Async.
        "Query", "QueryFirstOrDefault", "QuerySingleOrDefault", "QueryValue", "QueryValueOrDefault", "QueryValues", "Execute"
    ];

    private static readonly string[] ExecuteTypeNames = [
        "Elarion.Sql.SqlSessionExtensions", "Elarion.Sql.SqlDbConnectionExtensions", "Elarion.Sql.SqlWriteExtensions",
        "Elarion.Sql.SqlPagingExtensions", "Elarion.Sql.SqlInsertFromExtensions", "Elarion.Sql.SqlBatch"
    ];

    // The paging calls of the session (ADR-0168) run their statement as a derived table; the described text is that read,
    // without the order, seek and limit a request adds. The texts are SqlPagingExtensions' PagePrefix, PageSuffix,
    // CountPrefix and CountSuffix, which these must match byte for byte: a test holds both in step.
    private const string PageOffsetMethod = "QueryOffsetPageAsync";
    private const string PageKeysetMethod = "QueryKeysetPageAsync";
    private const string PageCountMethod = "QueryCountAsync";
    private const string PagePrefix = "SELECT * FROM (\n";
    private const string PageSuffix = "\n) AS elarion_page";
    private const string CountPrefix = "SELECT count(*) FROM (\n";
    private const string CountSuffix = "\n) AS elarion_count";

    // The insert from a query (ADR-0250): the described text is the whole insert, with the current tenant as a parameter.
    private const string InsertFromMethod = "InsertFromAsync";
    private const string InsertMissingFromMethod = "InsertMissingFromAsync";
    private const string UpsertFromMethod = "UpsertFromAsync";
    private const string InsertFromReturningMethod = "InsertFromReturningAsync";

    private enum StatementPartKind {
        Literal,
        Parameter,
        // A collection, expanded to one parameter per item: described as a list of one.
        Expansion,
        RecordTable,
        RecordSelect,
        ColumnToken
    }

    /// <summary>One piece of a fixed-text statement; a record's part is resolved against its model when the text is built.</summary>
    private sealed record StatementPart(StatementPartKind Kind, string? Text, string? RecordFqn, string? Member, bool Qualified);

    /// <summary>
    /// A call that passes a fixed-text statement, the record it reads when it reads one by its own mapper, and the text a
    /// paging call runs it inside (empty for any other call).
    /// </summary>
    private sealed record StatementSiteModel(
        EquatableArray<StatementPart> Parts, string? RecordFqn, string Prefix, string Suffix, LocationInfo Location) {
        // The namespace of the type the call is in: the module that reads (ADR-0171).
        public string ReaderNamespace { get; init; } = "";

        // Whether the member the call is in suppresses ELSQL068 (ADR-0190).
        public bool AcrossTenants { get; init; }

        // The call and the record it writes when the site is an insert from a query (ADR-0250).
        public InsertFromSiteModel? InsertFrom { get; init; }

        // The declared query the site is, whose answer is checked against the description (spec 0047).
        public DeclaredSiteModel? Declared { get; init; }
    }

    /// <summary>An insert from a query: the method called, and the record named as its type argument.</summary>
    private sealed record InsertFromSiteModel(string Method, string RecordFqn);

    /// <summary>A declared query's method as diagnostics name it, what its statement returns, and what it answers.</summary>
    private sealed record DeclaredSiteModel(string Label, QueryStatementKind Kind, QueryAnswerModel Answer);

    /// <summary>
    /// What the snapshot says about statements: whether to register them, whether to check them, and how; whether a read
    /// of another module's read surface must be described (ADR-0171), and whether the snapshot cannot be read.
    /// </summary>
    private sealed record StatementsInput(bool EmitCatalog, bool Check, EquatableArray<StatementDescriptionModel> Descriptions) {
        public bool Required { get; init; }

        public bool Unreadable { get; init; }
    }

    private sealed record StatementDescriptionModel(
        string Text, EquatableArray<ResultColumnModel> Columns, string? ErrorCode, string? ErrorMessage);

    private sealed record ResultColumnModel(string Name, string Type, bool? Nullable, string? Table, string? Column);

    /// <summary>
    /// A statement's text, or null when it is not fixed after all, what its check found, and the relation of another
    /// module's read surface it reads.
    /// </summary>
    private sealed record ResolvedStatement(string? Text, EquatableArray<DiagnosticInfo> Diagnostics) {
        // The caller's query of an insert from a query, which the tenant check reads: the insert around it writes the
        // current tenant by itself. Null for any other statement, whose whole text is the caller's.
        public string? Query { get; init; }

        public SurfaceRelation? ReadSurface { get; init; }
    }

    private static void InitializeStatements(IncrementalGeneratorInitializationContext context,
        IncrementalValuesProvider<SqlRecordModel?> completed, IncrementalValueProvider<SchemaInput> schema,
        IncrementalValueProvider<StatementsInput> described, IncrementalValueProvider<ReadSurfaceInput> surfaces,
        IncrementalValueProvider<EquatableArray<RowStatementModel>> rowStatements,
        IncrementalValuesProvider<DeclaredQueryModel> queries) {
        var sites = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => IsStatementCall(node),
                static (ctx, cancellationToken) => ReadStatementSite(ctx, cancellationToken))
            .Where(static site => site is not null)
            .WithTrackingName("SqlStatementSites");

        var records = completed.Collect()
            .Select(static (models, _) => models.Where(static model => model is { Emit: true }).Select(static model => model!)
                .OrderBy(static model => model.TypeFqn, StringComparer.Ordinal).ToImmutableArray().ToEquatableArray())
            .WithTrackingName("SqlStatementRecords");

        var resolved = sites.Combine(records).Combine(described.Combine(schema)).Combine(surfaces)
            .Select(static (pair, _) =>
                CheckTenant(
                    Resolve(pair.Left.Left.Left!, pair.Left.Left.Right, pair.Left.Right.Left, pair.Left.Right.Right, pair.Right),
                    pair.Left.Left.Left!, pair.Left.Left.Right))
            .WithTrackingName("SqlStatementsChecked");

        context.RegisterSourceOutput(resolved, static (spc, statement) => {
            foreach (var diagnostic in statement.Diagnostics) spc.ReportDiagnostic(diagnostic.ToDiagnostic());
        });

        // A declared query is a fixed-text statement whose text is its attribute's (ADR-0194): checked, tenant-checked
        // and registered as one, with the record its method answers as the record it reads.
        // A query with optional filters is one statement per query variant (spec 0044); a check the variants share is
        // reported once.
        var queryStatements = queries.Where(static query => query.Emit).Select(static (query, _) => query.Sites)
            .Combine(records).Combine(described.Combine(schema)).Combine(surfaces)
            .Select(static (pair, _) => pair.Left.Left.Left
                .Select(site => CheckTenant(
                    Resolve(site, pair.Left.Left.Right, pair.Left.Right.Left, pair.Left.Right.Right, pair.Right),
                    site, pair.Left.Left.Right))
                .ToImmutableArray().ToEquatableArray())
            .WithTrackingName("SqlDeclaredQueriesChecked");

        context.RegisterSourceOutput(queryStatements, static (spc, statements) => {
            foreach (var diagnostic in statements.SelectMany(static s => s.Diagnostics).Distinct())
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());
        });
        var resolvedQueries = queryStatements.SelectMany(static (statements, _) => statements);

        // The statements of the row records over a tenant-scoped table (ELSQL068): their filter is the only one they get.
        var rowTenants = rowStatements.Combine(records)
            .Select(static (pair, _) => CheckRowStatementTenants(pair.Left, pair.Right))
            .WithTrackingName("SqlRowStatementsTenantChecked");
        context.RegisterSourceOutput(rowTenants, static (spc, diagnostics) => {
            foreach (var diagnostic in diagnostics) spc.ReportDiagnostic(diagnostic.ToDiagnostic());
        });

        // A project without a snapshot that reads another module's read surface, said once (ELSQL045).
        var surfaceReads = completed.Collect()
            .Select(static (models, _) => models
                .Where(static model => model is { Emit: true, FromSchema: false, ReadSurface: not null })
                .Select(static model => model!.ReadSurface!.Relation))
            .Combine(resolved.Collect().Combine(resolvedQueries.Collect())
                .Select(static (pair, _) => pair.Left.Concat(pair.Right))
                .Select(static (statements, _) => statements.Where(static s => s.ReadSurface is not null)
                    .Select(static s => s.ReadSurface!.Relation)))
            .Select(static (pair, _) => pair.Left.Concat(pair.Right).Distinct(StringComparer.Ordinal)
                .OrderBy(static relation => relation, StringComparer.Ordinal).ToImmutableArray().ToEquatableArray())
            .Combine(schema.Select(static (input, _) => input.Present))
            .WithTrackingName("SqlReadSurfaceReads");
        context.RegisterSourceOutput(surfaceReads,
            static (spc, pair) => ReportSurfaceReadsWithoutSnapshot(spc, pair.Left, pair.Right));

        // The statements of the row records from a statement are registered with the others (ADR-0176).
        var catalog = resolved.Collect().Combine(resolvedQueries.Collect()).Combine(rowStatements)
            .Select(static (pair, _) => pair.Left.Left.Concat(pair.Left.Right).Select(static s => s.Text)
                .Concat(pair.Right.Select(static r => r.Text))
                .OfType<string>()
                .Distinct(StringComparer.Ordinal).OrderBy(static text => text, StringComparer.Ordinal)
                .ToImmutableArray().ToEquatableArray())
            .Combine(described.Select(static (input, _) => input.EmitCatalog))
            .Combine(context.CompilationProvider.Select(static (compilation, _) => compilation.AssemblyName ?? ""))
            .WithTrackingName("SqlStatementCatalog");

        context.RegisterSourceOutput(catalog, static (spc, pair) => {
            var ((texts, emit), assemblyName) = pair;
            if (emit && texts.Count > 0) EmitStatementCatalog(spc, texts, assemblyName);
        });
    }

    private static bool IsStatementCall(SyntaxNode node) {
        if (node is not InvocationExpressionSyntax invocation) return false;

        var name = invocation.Expression switch {
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            _ => null
        };
        if (name is null || Array.IndexOf(ExecuteMethodNames, name) < 0) return false;

        foreach (var argument in invocation.ArgumentList.Arguments)
            if (IsInterpolation(argument.Expression))
                return true;

        return false;
    }

    private static bool IsInterpolation(ExpressionSyntax expression) {
        return expression switch {
            InterpolatedStringExpressionSyntax => true,
            BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression) =>
                IsInterpolation(binary.Left) && IsInterpolation(binary.Right),
            ParenthesizedExpressionSyntax parenthesized => IsInterpolation(parenthesized.Expression),
            _ => false
        };
    }

    /// <summary>
    /// Reads the call. The generator sees the compilation before its own output, so a record's <c>Select</c>, <c>Table</c>
    /// and column tokens, and the <c>ISqlRecord&lt;T&gt;</c> that lets a read pick its overload, may not bind yet: the
    /// call is matched on its candidates, and such a hole on its syntax.
    /// </summary>
    private static StatementSiteModel? ReadStatementSite(GeneratorSyntaxContext ctx, CancellationToken cancellationToken) {
        var invocation = (InvocationExpressionSyntax)ctx.Node;
        var model = ctx.SemanticModel;
        var handler = model.Compilation.GetTypeByMetadataName(HandlerName);
        if (handler is null) return null;

        var info = model.GetSymbolInfo(invocation, cancellationToken);
        var candidates = (info.Symbol is IMethodSymbol bound ? [bound] : info.CandidateSymbols.OfType<IMethodSymbol>())
            .Where(static method => Array.IndexOf(ExecuteTypeNames,
                (method.ReducedFrom ?? method).ContainingType.ToDisplayString()) >= 0)
            .ToList();
        if (candidates.Count == 0) return null;

        var arguments = invocation.ArgumentList.Arguments;
        for (var index = 0; index < arguments.Count; index++) {
            var argument = arguments[index];
            if (!IsInterpolation(argument.Expression)) continue;

            var method = candidates.FirstOrDefault(candidate => ParameterOf(candidate, argument, index) is { } parameter
                                                                && SymbolEqualityComparer.Default.Equals(parameter.Type, handler));
            if (method is null) continue;

            var parts = new List<StatementPart>();
            if (!ReadParts(model.GetOperation(argument.Expression, cancellationToken), model, parts)) return null;

            var (prefix, suffix) = method.Name switch {
                PageOffsetMethod or PageKeysetMethod => (PagePrefix, PageSuffix),
                PageCountMethod => (CountPrefix, CountSuffix),
                _ => ("", "")
            };
            InsertFromSiteModel? insertFrom = null;
            if (method.Name is InsertFromMethod or InsertMissingFromMethod or UpsertFromMethod or InsertFromReturningMethod) {
                if (TypeArgumentRecord(invocation, model) is not { } written) return null;

                insertFrom = new InsertFromSiteModel(method.Name, written);
            }

            return new StatementSiteModel(parts.ToImmutableArray().ToEquatableArray(), RecordOf(invocation, method, model),
                prefix, suffix, LocationInfo.From(argument.Expression.GetLocation())) {
                ReaderNamespace = model.GetEnclosingSymbol(invocation.SpanStart, cancellationToken)?.ContainingNamespace
                    is { IsGlobalNamespace: false } ns
                    ? ns.ToDisplayString()
                    : "",
                AcrossTenants = SuppressesTenantCheck(model.GetEnclosingSymbol(invocation.SpanStart, cancellationToken)),
                InsertFrom = insertFrom
            };
        }

        return null;
    }

    /// <summary>The <c>[SqlRecord]</c> a call names as its one type argument, or null.</summary>
    private static string? TypeArgumentRecord(InvocationExpressionSyntax invocation, SemanticModel model) {
        var name = invocation.Expression switch {
            MemberAccessExpressionSyntax member => member.Name,
            SimpleNameSyntax simple => simple,
            _ => null
        };
        return name is GenericNameSyntax { TypeArgumentList.Arguments.Count: 1 } generic
               && model.GetTypeInfo(generic.TypeArgumentList.Arguments[0]).Type is INamedTypeSymbol type && IsSqlRecord(type)
            ? type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            : null;
    }

    /// <summary>
    /// The texts around the query of an insert from a query, as <c>SqlInsertFromTexts.Compose</c> writes them; null when the
    /// compilation does not generate the record, or the record cannot make the call, which does not build then.
    /// </summary>
    private static (string Prefix, string Suffix, bool BindsTenant)? InsertFromTexts(
        InsertFromSiteModel site, EquatableArray<SqlRecordModel> records) {
        var record = records.FirstOrDefault(r => r.TypeFqn == site.RecordFqn);
        if (record is null || !record.EmitSelfMapping) return null;

        var shape = record.HasKey ? new KeyShape(record) : null;
        var suffix = site.Method switch {
            InsertFromReturningMethod => InsertFromSuffix + " RETURNING " + AllColumns(record),
            InsertMissingFromMethod => shape is { HasInsertOrGet: true } ? InsertMissingFromSuffix(shape) : null,
            UpsertFromMethod => shape is { HasUpsert: true } ? UpsertFromSuffix(record, shape) : null,
            _ => InsertFromSuffix
        };
        // The current tenant is the statement's first parameter: the select list comes before the query.
        return suffix is null ? null : (InsertFromPrefix(record, "@p0"), suffix, record.Tenant is not null);
    }

    private static IParameterSymbol? ParameterOf(IMethodSymbol method, ArgumentSyntax argument, int index) {
        if (argument.NameColon is { } name)
            return method.Parameters.FirstOrDefault(p => p.Name == name.Name.Identifier.ValueText);

        return index < method.Parameters.Length ? method.Parameters[index] : null;
    }

    /// <summary>
    /// The record a read maps by its own mapper (<c>QueryAsync&lt;Order&gt;</c>), or a page reads (named, or inferred from
    /// its <c>SqlSortMap&lt;Order&gt;</c>); null for a write, a count or a mapper of the caller's.
    /// </summary>
    private static string? RecordOf(InvocationExpressionSyntax invocation, IMethodSymbol method, SemanticModel model) {
        if (!method.Name.StartsWith("Query", StringComparison.Ordinal) || method.Name == PageCountMethod) return null;
        if (method.Parameters.Any(static p => p.Type is INamedTypeSymbol { Name: "ISqlRowMapper" })) return null;

        var name = invocation.Expression switch {
            MemberAccessExpressionSyntax member => member.Name,
            SimpleNameSyntax simple => simple,
            _ => null
        };
        var record = name is GenericNameSyntax { TypeArgumentList.Arguments.Count: 1 } generic
            ? model.GetTypeInfo(generic.TypeArgumentList.Arguments[0]).Type
            : method.Name is PageOffsetMethod or PageKeysetMethod ? SortMapRecord(invocation, model) : null;

        return record is INamedTypeSymbol type && IsSqlRecord(type)
            ? type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            : null;
    }

    /// <summary>The record of the <c>SqlSortMap&lt;T&gt;</c> a page call passes, which infers its <c>T</c>.</summary>
    private static ITypeSymbol? SortMapRecord(InvocationExpressionSyntax invocation, SemanticModel model) {
        foreach (var argument in invocation.ArgumentList.Arguments)
            if (model.GetTypeInfo(argument.Expression).Type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } map
                && map.ConstructedFrom.ToDisplayString() == "Elarion.Sql.SqlSortMap<T>")
                return map.TypeArguments[0];

        return null;
    }

    private static bool IsSqlRecord(ITypeSymbol type) {
        return type.GetAttributes().Any(static a => a.AttributeClass?.ToDisplayString() == SqlRecordAttributeName);
    }

    /// <summary>The parts of an interpolated statement; false when a hole makes the text a matter of run time.</summary>
    private static bool ReadParts(IOperation? operation, SemanticModel model, List<StatementPart> parts) {
        switch (operation) {
            case IInterpolatedStringHandlerCreationOperation creation:
                return ReadParts(creation.Content, model, parts);
            case IConversionOperation conversion:
                return ReadParts(conversion.Operand, model, parts);
            case IParenthesizedOperation parenthesized:
                return ReadParts(parenthesized.Operand, model, parts);
            case IInterpolatedStringAdditionOperation addition:
                return ReadParts(addition.Left, model, parts) && ReadParts(addition.Right, model, parts);
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Add } binary:
                return ReadParts(binary.LeftOperand, model, parts) && ReadParts(binary.RightOperand, model, parts);
            case IInterpolatedStringOperation interpolated:
                foreach (var part in interpolated.Parts)
                    switch (part) {
                        case IInterpolatedStringAppendOperation { AppendCall: IInvocationOperation { Arguments.Length: > 0 } call }:
                            var argument = call.Arguments[0].Value;
                            if (part.Kind == OperationKind.InterpolatedStringAppendLiteral) {
                                if (argument.ConstantValue.Value is not string literal) return false;

                                parts.Add(new StatementPart(StatementPartKind.Literal, literal, null, null, false));
                            }
                            else if (ReadHole(argument, model) is { } hole) {
                                parts.Add(hole);
                            }
                            else {
                                return false;
                            }

                            break;
                        // A hole that does not bind (a generated member) leaves its AppendFormatted call invalid.
                        case IInterpolatedStringAppendOperation { Kind: OperationKind.InterpolatedStringAppendFormatted, Syntax: InterpolationSyntax syntax }:
                            if (model.GetOperation(syntax.Expression) is not { } unbound || ReadHole(unbound, model) is not { } read1)
                                return false;

                            parts.Add(read1);
                            break;
                        case IInterpolatedStringTextOperation text:
                            if (text.Text.ConstantValue.Value is not string value) return false;

                            parts.Add(new StatementPart(StatementPartKind.Literal, value, null, null, false));
                            break;
                        case IInterpolationOperation { Alignment: null, FormatString: null } interpolation:
                            if (ReadHole(interpolation.Expression, model) is not { } read) return false;

                            parts.Add(read);
                            break;
                        default:
                            return false;
                    }

                return true;
            default:
                return false;
        }
    }

    /// <summary>What a hole adds to the text: a parameter, a list of parameters, or text the build knows; null when it does not.</summary>
    private static StatementPart? ReadHole(IOperation hole, SemanticModel model) {
        while (hole is IConversionOperation { IsImplicit: true } conversion) hole = conversion.Operand;

        var type = hole.Type;
        if (hole is IInvalidOperation || type is null || type.TypeKind == TypeKind.Error)
            return ReadUnboundHole(hole.Syntax as ExpressionSyntax, model);

        switch (type.ToDisplayString()) {
            case "Elarion.Sql.SqlStatement":
                return ReadFragment(hole, model);
            case "Elarion.Sql.SqlArray":
                return new StatementPart(StatementPartKind.Parameter, null, null, null, false);
            case "Elarion.Sql.SqlWhere" or "Elarion.Sql.SqlOrderBy":
                return null;
        }

        if (type is INamedTypeSymbol { IsGenericType: true } named && named.ConstructedFrom.ToDisplayString() == "Elarion.Sql.SqlColumn<TRecord>")
            return ReadReferencedToken(hole, model);

        // A value whose type does not say what it holds may be a fragment at run time.
        if (type.SpecialType == SpecialType.System_Object || type.TypeKind is TypeKind.TypeParameter or TypeKind.Interface
                                                             && !SqlArrayContextAnalyzer.IsExpandedCollection(type))
            return null;

        return new StatementPart(
            SqlArrayContextAnalyzer.IsExpandedCollection(type) ? StatementPartKind.Expansion : StatementPartKind.Parameter,
            null, null, null, false);
    }

    /// <summary>
    /// A hole that does not bind before the generator's output exists: <c>Order.Select</c>, <c>Order.Table</c>,
    /// <c>Order.SqlColumns.Name</c> and its <c>Qualified</c>, or a generated property used as a value.
    /// </summary>
    private static StatementPart? ReadUnboundHole(ExpressionSyntax? expression, SemanticModel model) {
        if (expression is not MemberAccessExpressionSyntax member) return null;

        var name = member.Name.Identifier.ValueText;
        if (name is "Select" or "Table" && RecordType(member.Expression, model) is { } record)
            return new StatementPart(name == "Select" ? StatementPartKind.RecordSelect : StatementPartKind.RecordTable,
                null, record, null, false);

        var qualified = false;
        var token = member;
        if (name == "Qualified" && member.Expression is MemberAccessExpressionSyntax inner) {
            qualified = true;
            token = inner;
        }

        if (token.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "SqlColumns" } columns
            && RecordType(columns.Expression, model) is { } owner)
            return new StatementPart(StatementPartKind.ColumnToken, null, owner, token.Name.Identifier.ValueText, qualified);

        // A property the generator writes, read from a value (row.Name of a record from the schema): a parameter.
        var root = member.Expression;
        while (root is MemberAccessExpressionSyntax access) root = access.Expression;
        return model.GetSymbolInfo(root).Symbol is ILocalSymbol or IParameterSymbol or IFieldSymbol { IsStatic: false }
            or IPropertySymbol { IsStatic: false }
            ? new StatementPart(StatementPartKind.Parameter, null, null, null, false)
            : null;
    }

    private static string? RecordType(ExpressionSyntax expression, SemanticModel model) {
        return model.GetSymbolInfo(expression).Symbol is INamedTypeSymbol type && IsSqlRecord(type)
            ? type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            : null;
    }

    /// <summary>
    /// A <c>SqlStatement</c> hole whose text the build knows: a record's <c>Table</c> or <c>Select</c>,
    /// <c>SqlStatement.Verbatim</c> of a constant, or <c>SqlStatement.Empty</c>.
    /// </summary>
    private static StatementPart? ReadFragment(IOperation hole, SemanticModel model) {
        switch (hole) {
            case IPropertyReferenceOperation { Property: { IsStatic: true, Name: "Table" or "Select" } property }
                when IsSqlRecord(property.ContainingType):
                if (SymbolEqualityComparer.Default.Equals(property.ContainingAssembly, model.Compilation.Assembly))
                    return new StatementPart(property.Name == "Select" ? StatementPartKind.RecordSelect : StatementPartKind.RecordTable,
                        null, property.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), null, false);

                // A record of another assembly: its mapper's constants hold the text.
                return MapperConstant(property.ContainingType, property.Name == "Select" ? "Select" : "TableName", model) is { } text
                    ? new StatementPart(StatementPartKind.Literal, text, null, null, false)
                    : null;
            case IInvocationOperation { TargetMethod: { Name: "Verbatim", ContainingType: var container }, Arguments.Length: 1 } verbatim
                when container.ToDisplayString() == "Elarion.Sql.SqlStatement"
                     && verbatim.Arguments[0].Value.ConstantValue.Value is string constant:
                return new StatementPart(StatementPartKind.Literal, constant, null, null, false);
            case IFieldReferenceOperation { Field: { IsStatic: true, Name: "Empty", ContainingType: var empty } }
                when empty.ToDisplayString() == "Elarion.Sql.SqlStatement":
                return new StatementPart(StatementPartKind.Literal, "", null, null, false);
            default:
                return null;
        }
    }

    /// <summary>A column token of a record of another assembly, whose generated members bind: its text from the mapper's constants.</summary>
    private static StatementPart? ReadReferencedToken(IOperation hole, SemanticModel model) {
        var qualified = false;
        if (hole is IPropertyReferenceOperation { Property.Name: "Qualified", Instance: { } instance }) {
            qualified = true;
            hole = instance;
        }

        if (hole is not IPropertyReferenceOperation { Property: { IsStatic: true, ContainingType: { Name: "SqlColumns", ContainingType: { } record } } token }
            || !IsSqlRecord(record))
            return null;

        if (SymbolEqualityComparer.Default.Equals(record.ContainingAssembly, model.Compilation.Assembly))
            return new StatementPart(StatementPartKind.ColumnToken, null,
                record.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), token.Name, qualified);

        var column = MapperConstant(record, "Columns." + token.Name, model);
        var table = MapperConstant(record, "TableName", model);
        return column is null || table is null
            ? null
            : new StatementPart(StatementPartKind.Literal, qualified ? table + "." + column : column, null, null, false);
    }

    /// <summary>A constant of a record's generated mapper (<c>OrderSqlMapper.Select</c>, <c>OrderSqlMapper.Columns.Id</c>).</summary>
    private static string? MapperConstant(INamedTypeSymbol record, string path, SemanticModel model) {
        var mapper = record.ContainingNamespace is { IsGlobalNamespace: false } ns
            ? ns.ToDisplayString() + "." + record.Name + "SqlMapper"
            : record.Name + "SqlMapper";
        INamespaceOrTypeSymbol? current = model.Compilation.GetTypeByMetadataName(mapper);
        var names = path.Split('.');
        for (var i = 0; i < names.Length - 1 && current is not null; i++)
            current = current.GetTypeMembers(names[i]).FirstOrDefault();

        return current?.GetMembers(names[names.Length - 1]).OfType<IFieldSymbol>().FirstOrDefault()?.ConstantValue as string;
    }

    /// <summary>The statement's text with every record part resolved, and its check against its description.</summary>
    private static ResolvedStatement Resolve(StatementSiteModel site, EquatableArray<SqlRecordModel> records,
        StatementsInput described, SchemaInput schema, ReadSurfaceInput surfaces) {
        var builder = new StringBuilder(site.Prefix);
        var parameter = 0;
        var suffix = site.Suffix;
        if (site.InsertFrom is { } insertFrom) {
            if (InsertFromTexts(insertFrom, records) is not { } texts)
                return new ResolvedStatement(null, EquatableArray<DiagnosticInfo>.Empty);

            builder.Append(texts.Prefix);
            suffix = texts.Suffix;
            if (texts.BindsTenant) parameter = 1;
        }

        var start = builder.Length;
        foreach (var part in site.Parts)
            switch (part.Kind) {
                case StatementPartKind.Literal:
                    builder.Append(part.Text);
                    break;
                case StatementPartKind.Parameter:
                    builder.Append("@p").Append(parameter++);
                    break;
                case StatementPartKind.Expansion:
                    builder.Append("(@p").Append(parameter++).Append(')');
                    break;
                default:
                    var record = records.FirstOrDefault(r => r.TypeFqn == part.RecordFqn);
                    if (record is null || !record.EmitSelfMapping) return new ResolvedStatement(null, EquatableArray<DiagnosticInfo>.Empty);

                    if (part.Kind == StatementPartKind.RecordTable) {
                        builder.Append(record.TableName);
                    }
                    else if (part.Kind == StatementPartKind.RecordSelect) {
                        builder.Append(record.SelectSql);
                    }
                    else {
                        var column = record.Columns.FirstOrDefault(c => c.Name == part.Member);
                        if (column is null) return new ResolvedStatement(null, EquatableArray<DiagnosticInfo>.Empty);

                        builder.Append(part.Qualified ? record.TableName + "." + column.SqlName : column.SqlName);
                    }

                    break;
            }

        var query = site.InsertFrom is null ? null : builder.ToString(start, builder.Length - start);
        var text = builder.Append(suffix).ToString();
        // A read of another module's read surface the snapshot does not describe fails the build (ADR-0171), where any
        // other statement warns; a stale snapshot, SQLite's or none switches the check off as for every statement.
        var surface = surfaces.ForeignSurfaceIn(site.ReaderNamespace, text);
        var strict = surface is not null && surfaces.Strict && described.Required;
        if (!described.Check || schema.Schema is not { } snapshot) {
            var reason = described.Unreadable ? "the schema snapshot cannot be read" : "the schema snapshot describes no statement";
            return new ResolvedStatement(text, strict
                ? ImmutableArray.Create(DiagnosticInfo.Create(SurfaceStatementNotChecked, site.Location, surface!.Relation,
                    surface.Owner, reason)).ToEquatableArray()
                : EquatableArray<DiagnosticInfo>.Empty) { ReadSurface = surface, Query = query };
        }

        var description = described.Descriptions.FirstOrDefault(d => d.Text == text);
        if (description is null)
            return new ResolvedStatement(text, ImmutableArray.Create(strict
                ? DiagnosticInfo.Create(SurfaceStatementNotChecked, site.Location, surface!.Relation, surface.Owner,
                    "the schema snapshot does not describe it")
                : DiagnosticInfo.Create(StatementNotDescribed, site.Location)).ToEquatableArray()) { ReadSurface = surface, Query = query };

        var diagnostics = new List<DiagnosticInfo>();
        if (description.ErrorCode is not null) {
            diagnostics.Add(DiagnosticInfo.Create(StatementRefused, site.Location, description.ErrorCode, description.ErrorMessage ?? ""));
        }
        else if (site.Declared is { } declared && CheckDeclaredKind(declared, description, site.Location, diagnostics)) {
            if (declared.Answer.Shape == QueryAnswerShape.Value)
                CheckValue(declared, description, snapshot, site.Location, diagnostics);
            else if (declared.Answer.Row is { } row)
                CheckRow(declared, row, description, snapshot, site.Location, diagnostics);
            else if (site.RecordFqn is not null && records.FirstOrDefault(r => r.TypeFqn == site.RecordFqn) is { } answered)
                CheckResult(answered, description, snapshot, site.Location, diagnostics);
        }
        else if (site.Declared is null && site.RecordFqn is not null && records.FirstOrDefault(r => r.TypeFqn == site.RecordFqn) is { } read) {
            CheckResult(read, description, snapshot, site.Location, diagnostics);
        }

        return new ResolvedStatement(text, diagnostics.ToImmutableArray().ToEquatableArray()) { ReadSurface = surface, Query = query };
    }

    /// <summary>
    /// Whether a declared query's answer agrees with the described result (FR-007): a statement read as returning rows
    /// has result columns, and one read as changing rows or as neither has none, unless the method answers nothing.
    /// </summary>
    private static bool CheckDeclaredKind(DeclaredSiteModel declared, StatementDescriptionModel description,
        LocationInfo location, List<DiagnosticInfo> diagnostics) {
        var answer = declared.Answer;
        if (answer.Shape == QueryAnswerShape.None) return false;

        var returnsRows = declared.Kind == QueryStatementKind.ReturnsRows;
        if (returnsRows == description.Columns.Count > 0) return true;

        diagnostics.Add(DiagnosticInfo.Create(QueryAnswerMismatch, location, declared.Label, answer.Display, returnsRows
            ? "the schema snapshot describes its statement with no result column; answer " + AnswerNothing
            : "the schema snapshot describes its statement with result columns, which it reads as returning none; "
              + "answer " + AnswerNothing + ", or write the SQL so it returns the rows"));
        return false;
    }

    /// <summary>A declared query's single value against its one result column (FR-015).</summary>
    private static void CheckValue(DeclaredSiteModel declared, StatementDescriptionModel description, SchemaModel schema,
        LocationInfo location, List<DiagnosticInfo> diagnostics) {
        var value = declared.Answer.Value!;
        var shown = value.ValueTypeFqn.Replace("global::", "");
        if (description.Columns.Count != 1) {
            diagnostics.Add(DiagnosticInfo.Create(QueryValueColumns, location, declared.Label, shown,
                description.Columns.Count.ToString(CultureInfo.InvariantCulture)));
            return;
        }

        var (type, method) = SplitLabel(declared.Label);
        CheckColumn(type, method, value, value.IsNullable, description.Columns[0], schema, location, diagnostics);
    }

    /// <summary>A declared query's plain row type against the result (FR-014): every member and every column matched.</summary>
    private static void CheckRow(DeclaredSiteModel declared, PlainRowModel row, StatementDescriptionModel description,
        SchemaModel schema, LocationInfo location, List<DiagnosticInfo> diagnostics) {
        var type = declared.Answer.ElementFqn.Replace("global::", "");
        foreach (var member in row.Members) {
            var matching = description.Columns.Where(c => MatchesMember(c.Name, member)).ToList();
            if (matching.Count == 0) {
                diagnostics.Add(DiagnosticInfo.Create(ResultColumnMissing, location, type, member.Name, member.Column));
                continue;
            }

            if (matching.Count > 1) {
                diagnostics.Add(DiagnosticInfo.Create(QueryRowTypeUnsupported, location, declared.Label, type,
                    "has the member '" + member.Name + "', which the result columns '" + matching[0].Name + "' and '"
                    + matching[1].Name + "' both match; name one of them after another member with AS"));
                continue;
            }

            var result = matching[0];

            CheckColumn(type, member.Name, member.Value, member.Nullable, result, schema, location, diagnostics);
        }

        foreach (var column in description.Columns)
            if (!row.Members.Any(member => MatchesMember(column.Name, member)))
                diagnostics.Add(DiagnosticInfo.Create(QueryColumnUnread, location, declared.Label, type, column.Name));
    }

    /// <summary>One result column against the value read from it: of a type it holds, and not NULL when the value cannot be.</summary>
    private static void CheckColumn(string owner, string label, ColumnModel value, bool nullable, ResultColumnModel result,
        SchemaModel schema, LocationInfo location, List<DiagnosticInfo> diagnostics) {
        if (!Holds(schema, value, result.Type))
            diagnostics.Add(DiagnosticInfo.Create(ResultColumnTypeMismatch, location, owner, label,
                value.ValueTypeFqn.Replace("global::", ""), result.Name, result.Type));

        if (!nullable && result.Nullable == true)
            diagnostics.Add(DiagnosticInfo.Create(ResultColumnNullable, location, owner, label, result.Name,
                result.Table ?? "", result.Column ?? ""));
    }

    private static (string Type, string Method) SplitLabel(string label) {
        var dot = label.LastIndexOf('.');
        return dot < 0 ? ("", label) : (label.Substring(0, dot), label.Substring(dot + 1));
    }

    /// <summary>Every column the record maps against the statement's result: present, of a type it holds, and not NULL when the property cannot be.</summary>
    private static void CheckResult(SqlRecordModel record, StatementDescriptionModel description, SchemaModel schema,
        LocationInfo location, List<DiagnosticInfo> diagnostics) {
        foreach (var column in record.Columns) {
            var label = column.MemberName is null ? column.PropertyName : column.PropertyName + "." + column.MemberName;
            var result = SqlNames.Find(description.Columns, static c => c.Name, column.ColumnName);
            if (result is null) {
                diagnostics.Add(DiagnosticInfo.Create(ResultColumnMissing, location, record.TypeFqn, label, column.ColumnName));
                continue;
            }

            if (!Holds(schema, column, result.Type))
                diagnostics.Add(DiagnosticInfo.Create(ResultColumnTypeMismatch, location, record.TypeFqn, label,
                    (column.PropertyTypeFqn.Length > 0 ? column.PropertyTypeFqn : column.ValueTypeFqn).Replace("global::", ""),
                    result.Name, result.Type));

            if (!column.IsNullable && !column.GroupIsNullable && result.Nullable == true)
                diagnostics.Add(DiagnosticInfo.Create(ResultColumnNullable, location, record.TypeFqn, label, result.Name,
                    result.Table ?? "", result.Column ?? ""));
        }
    }

    private static EquatableArray<StatementDescriptionModel> ReadStatements(Dictionary<string, object?> document) {
        if (!document.TryGetValue("statements", out var value) || value is not List<object?> list)
            return EquatableArray<StatementDescriptionModel>.Empty;

        return list.OfType<Dictionary<string, object?>>()
            .Select(statement => new StatementDescriptionModel(
                Text(statement, "text") ?? "",
                (statement.TryGetValue("columns", out var columns) && columns is List<object?> columnList
                    ? columnList.OfType<Dictionary<string, object?>>().Select(column => new ResultColumnModel(
                        Text(column, "name") ?? "",
                        Text(column, "type") ?? "",
                        column.TryGetValue("nullable", out var nullable) && nullable is bool flag ? flag : null,
                        Text(column, "table"),
                        Text(column, "column"))).ToImmutableArray()
                    : ImmutableArray<ResultColumnModel>.Empty).ToEquatableArray(),
                statement.TryGetValue("error", out var error) && error is Dictionary<string, object?> refused ? Text(refused, "code") ?? "" : null,
                error is Dictionary<string, object?> refusal ? Text(refusal, "message") : null))
            .ToImmutableArray()
            .ToEquatableArray();

        static string? Text(Dictionary<string, object?> element, string name) {
            return element.TryGetValue(name, out var text) ? text as string : null;
        }
    }

    /// <summary>The assembly's fixed-text statements, registered when it is loaded, for <c>db snapshot</c> to describe.</summary>
    private static void EmitStatementCatalog(SourceProductionContext context, EquatableArray<string> texts, string assemblyName) {
        var builder = new StringBuilder();
        builder.AppendLine($$"""
                             // <auto-generated/>
                             #nullable enable
                             #pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.

                             namespace Elarion.Sql.Generated;

                             /// <summary>
                             /// This assembly's fixed-text statements (ADR-0159), registered when the assembly is loaded, for
                             /// 'db snapshot' to describe them on the throwaway database.
                             /// </summary>
                             internal static class {{Sanitize(assemblyName)}}SqlStatements {
                                 [global::System.Runtime.CompilerServices.ModuleInitializer]
                                 internal static void Register() {
                                     global::Elarion.Sql.SqlDescribedStatements.Register(
                             """);
        for (var i = 0; i < texts.Count; i++)
            builder.Append("            ").Append(SourceLiterals.String(texts[i])).AppendLine(i < texts.Count - 1 ? "," : ");");

        builder.AppendLine("""
                               }
                           }
                           """);
        context.AddSource("ElarionSqlStatements.g.cs", SourceText.From(builder.ToString(), Encoding.UTF8));
    }

    private static string XmlText(string text) {
        return text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
    }
}
