using System.Collections.Immutable;
using System.Text;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Sql.Generators;

/// <summary>
/// Row records from a statement (ADR-0176): <c>[SqlRecord(FromStatement = nameof(Query))]</c> names a static member of
/// the record that builds one fixed-text statement. The generator registers its text for <c>db snapshot</c>, and writes
/// the record's properties from the statement's description in the schema snapshot, in the same pass that writes its
/// mapper: the description is the shape, so the generator never needs to see the properties it writes. A property the
/// record declares replaces the generated one and is checked against its result column.
/// </summary>
public sealed partial class SqlRecordMapperGenerator {
    private static readonly DiagnosticDescriptor RowStatementInvalid = new(
        "ELSQL063",
        "A row record from a statement cannot be generated",
        "[SqlRecord] type '{0}' is a row record from a statement, and {1}",
        "Elarion.Sql",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor RowStatementWaiting = new(
        "ELSQL064",
        "A row record from a statement waits for its description",
        "[SqlRecord] type '{0}' is a row record from a statement, and {1}; it has only the properties it declares until "
        + "'db snapshot' describes the statement",
        "Elarion.Sql",
        DiagnosticSeverity.Warning,
        true);

    /// <summary>
    /// The text of a row record's statement, or why the build cannot know it, with where the record is and whether its
    /// statement suppresses the tenant check (ELSQL068).
    /// </summary>
    private sealed record RowStatementModel(string TypeFqn, string? Text, string? Problem) {
        public LocationInfo Location { get; init; }

        public bool AcrossTenants { get; init; }
    }

    /// <summary>
    /// Reads the statement a row record names: a static property, method or field of the record that returns
    /// <c>new SqlStatement($"…")</c> of one fixed-text interpolated string. Null when it is one, else what is wrong.
    /// </summary>
    private static string? ReadRowStatement(INamedTypeSymbol type, string memberName, string? tableName, bool fromSchema,
        List<ColumnModel> columns, Compilation compilation, out EquatableArray<StatementPart> parts) {
        parts = EquatableArray<StatementPart>.Empty;
        if (fromSchema) return "it is also a record from the schema; choose one of FromSchema and FromStatement";
        if (tableName is not null) return "it names the table '" + tableName + "'; a row record maps no table, leave the name out";
        if (columns.Any(static column => column.IsKey))
            return "it declares a key; a row record is read, not written, so it has none";

        var members = type.GetMembers(memberName)
            .Where(static member => member is IPropertySymbol or IFieldSymbol or IMethodSymbol { MethodKind: MethodKind.Ordinary })
            .ToList();
        if (members.Count == 0) return "it has no member '" + memberName + "' that FromStatement names";
        if (members.Count > 1) return "it has " + members.Count + " members '" + memberName + "'; FromStatement names one";

        var symbol = members[0];
        var returned = symbol switch {
            IPropertySymbol property => property.Type,
            IFieldSymbol field => field.Type,
            IMethodSymbol method => method.ReturnType,
            _ => null
        };
        if (!symbol.IsStatic || returned?.ToDisplayString() != "Elarion.Sql.SqlStatement")
            return "'" + memberName + "' is not a static member that returns SqlStatement";

        var syntax = symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        var body = syntax switch {
            PropertyDeclarationSyntax property => property.ExpressionBody?.Expression
                                                  ?? property.Initializer?.Value
                                                  ?? Getter(property.AccessorList),
            MethodDeclarationSyntax method => method.ExpressionBody?.Expression ?? Returned(method.Body),
            VariableDeclaratorSyntax field => field.Initializer?.Value,
            _ => null
        };
        while (body is ParenthesizedExpressionSyntax parenthesized) body = parenthesized.Expression;

        var argument = body is BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: { Count: 1 } arguments }
            ? arguments[0].Expression
            : null;
        if (body is null || argument is null || !IsInterpolation(argument))
            return "'" + memberName + "' does not return new SqlStatement($\"…\") of one interpolated string";

        var model = compilation.GetSemanticModel(body.SyntaxTree);
        if (model.GetOperation(body) is not Microsoft.CodeAnalysis.Operations.IObjectCreationOperation creation
            || creation.Constructor?.ContainingType.ToDisplayString() != "Elarion.Sql.SqlStatement")
            return "'" + memberName + "' does not return new SqlStatement($\"…\") of one interpolated string";

        var read = new List<StatementPart>();
        if (!ReadParts(model.GetOperation(argument), model, read))
            return "the statement of '" + memberName + "' is not fixed text: a hole adds SQL the build cannot know "
                   + "(a SqlWhere, a SqlOrderBy, a fragment in a variable, or a value of type object)";

        var typeFqn = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (read.Any(part => part.RecordFqn == typeFqn))
            return "the statement of '" + memberName + "' uses the record's own generated members, which come from it";

        parts = read.ToImmutableArray().ToEquatableArray();
        return null;

        static ExpressionSyntax? Getter(AccessorListSyntax? accessors) {
            var getter = accessors?.Accessors.FirstOrDefault(static a => a.Keyword.ValueText == "get");
            return getter?.ExpressionBody?.Expression ?? Returned(getter?.Body);
        }

        static ExpressionSyntax? Returned(BlockSyntax? block) {
            return block is { Statements: { Count: 1 } statements } && statements[0] is ReturnStatementSyntax { Expression: { } expression }
                ? expression
                : null;
        }
    }

    /// <summary>
    /// The texts of the row records' statements, built the way a call's statement is: a record's <c>Table</c>, its
    /// <c>Select</c> and its column tokens resolved against the record as declared. A record whose shape comes from the
    /// snapshot (from the schema or from a statement) has no <c>Select</c> or generated column the build knows yet.
    /// </summary>
    private static EquatableArray<RowStatementModel> ResolveRowStatements(ImmutableArray<SqlRecordModel?> models) {
        var rows = new List<RowStatementModel>();
        foreach (var model in models) {
            if (model is not { Emit: true, FromStatement: not null }) continue;

            var builder = new StringBuilder();
            var parameter = 0;
            string? problem = null;
            foreach (var part in model.StatementParts) {
                switch (part.Kind) {
                    case StatementPartKind.Literal:
                        builder.Append(part.Text);
                        continue;
                    case StatementPartKind.Parameter:
                        builder.Append("@p").Append(parameter++);
                        continue;
                    case StatementPartKind.Expansion:
                        builder.Append("(@p").Append(parameter++).Append(')');
                        continue;
                }

                var record = models.FirstOrDefault(r => r is { Emit: true } && r.TypeFqn == part.RecordFqn);
                var shaped = record is { FromSchema: true } || record?.FromStatement is not null;
                var column = record?.Columns.FirstOrDefault(c => c.Name == part.Member);
                if (record is null) {
                    problem = "its statement uses '" + Show(part.RecordFqn) + "', which has no mapper";
                }
                else if (part.Kind == StatementPartKind.RecordTable) {
                    builder.Append(record.TableName);
                }
                else if (part.Kind == StatementPartKind.RecordSelect && !shaped) {
                    builder.Append(record.SelectSql);
                }
                else if (part.Kind == StatementPartKind.ColumnToken && column is not null) {
                    builder.Append(part.Qualified ? record.TableName + "." + column.SqlName : column.SqlName);
                }
                else {
                    problem = "its statement uses " + (part.Kind == StatementPartKind.RecordSelect ? "the Select" : "a column token")
                              + " of '" + Show(part.RecordFqn) + "', whose columns come from the schema snapshot; "
                              + "name the columns in the text";
                }

                if (problem is not null) break;
            }

            rows.Add((problem is null
                ? new RowStatementModel(model.TypeFqn, builder.ToString(), null)
                : new RowStatementModel(model.TypeFqn, null, problem)) with {
                Location = model.Location,
                AcrossTenants = model.StatementAcrossTenants
            });
        }

        return rows.ToImmutableArray().ToEquatableArray();

        static string Show(string? fqn) {
            return (fqn ?? "").Replace("global::", "");
        }
    }

    /// <summary>
    /// A row record with its statement's description applied: a property for each result column the record does not
    /// declare, and every declared one checked against its column. Without a description the record keeps the
    /// properties it declares, with a warning.
    /// </summary>
    private static SqlRecordModel CompleteFromStatement(SqlRecordModel model, SchemaInput input,
        EquatableArray<RowStatementModel> rows, StatementsInput described, SqlProviderKind provider) {
        if (!model.Emit) return model;

        var diagnostics = model.Diagnostics.ToList();
        var row = rows.FirstOrDefault(r => r.TypeFqn == model.TypeFqn);
        if (row?.Text is null) return Invalid(row?.Problem ?? "its statement cannot be read");

        var schema = input.Schema;
        if (schema is { IsPostgreSql: false })
            return Invalid("the schema snapshot is " + schema.Provider + "'s, which describes no statement; a row record "
                           + "from a statement needs PostgreSQL");

        var waiting = schema is null ? "the project has no readable schema snapshot (" + SnapshotFileName + ")"
            : schema.Stale ? "the schema snapshot is older than the migration scripts"
            : !described.Check ? "the schema snapshot describes no statement yet"
            : null;
        var description = waiting is null ? described.Descriptions.FirstOrDefault(d => d.Text == row.Text) : null;
        if (waiting is null && description is null) waiting = "the schema snapshot does not describe its statement";

        if (waiting is not null) {
            diagnostics.Add(DiagnosticInfo.Create(RowStatementWaiting, model.Location, model.TypeFqn, waiting));
            return Keep();
        }

        if (description!.ErrorCode is not null) {
            diagnostics.Add(DiagnosticInfo.Create(StatementRefused, model.Location, description.ErrorCode,
                description.ErrorMessage ?? ""));
            return Keep();
        }

        // The properties go into a partial of the record; ELSQL010 says what to do.
        if (!model.IsPartial) return model with { Emit = false, EmitSelfMapping = false };

        var columns = model.Columns.ToList();
        var properties = new List<GeneratedPropertyModel>();
        var taken = new HashSet<string>(model.MemberNames, StringComparer.Ordinal) { model.TypeName };
        foreach (var reserved in ReservedMemberNames) taken.Add(reserved);
        taken.Add("InsertCommandText");

        // The declared properties on the result's columns, by the rule of any name (ADR-0185).
        var reported = diagnostics.Count;
        columns = ResolveColumnNames(model, [.. description.Columns.Select(static c => c.Name)], columns, true,
            "the statement's result", diagnostics);
        if (diagnostics.Count > reported) return Off();

        model = model with { Columns = columns.ToEquatableArray() };
        foreach (var result in description.Columns) {
            if (model.Columns.Any(c => c.ColumnName == result.Name)) continue;

            var mapped = MapSchemaType(schema!, result.Type, provider);
            if (mapped is null) {
                diagnostics.Add(DiagnosticInfo.Create(RowStatementInvalid, model.Location, model.TypeFqn,
                    "the result column '" + result.Name + "' has the type '" + result.Type + "', which it does not map; "
                    + "declare the property with the type it holds"));
                continue;
            }

            var name = PropertyName(result.Name);
            if (name.Length == 0 || !taken.Add(name)) {
                diagnostics.Add(DiagnosticInfo.Create(RowStatementInvalid, model.Location, model.TypeFqn,
                    "the property '" + name + "' for the result column '" + result.Name + "' collides with a member or "
                    + "another result column; name the column apart in the statement (AS …), or declare the property "
                    + "under another name ([SqlColumn(\"" + result.Name + "\")])"));
                continue;
            }

            // Nullable unless the description says the column cannot be NULL: an expression's nullability is unknown.
            var (read, isValueType, element) = mapped.Value;
            var nullable = result.Nullable != false;
            var propertyType = read + (nullable ? "?" : "");
            var column = new ColumnModel(
                name, name, result.Name, ColumnKind.Scalar, read, read, nullable, isValueType, -1, propertyType,
                false, false, false) {
                Location = model.Location,
                IsDeclaredNullable = nullable,
                NpgsqlDbType = read == "uint" ? "Xid" : null,
                DataTypeName = VectorTypeOf(schema!, result.Type)
            };
            columns.Add(element is null
                ? column
                : column with {
                    Kind = ColumnKind.Array,
                    Shape = CollectionShape.Array,
                    ElementKind = ColumnKind.Scalar,
                    ElementReadFqn = element,
                    ElementValueFqn = element,
                    NpgsqlDbType = null
                });
            properties.Add(new GeneratedPropertyModel(name, propertyType, !nullable, false,
                "The result column '" + result.Name + "'"
                + (result.Table is not null && result.Column is not null ? ", read from " + result.Table + "." + result.Column : "")
                + ", of the statement '" + model.FromStatement + "'."));
        }

        if (diagnostics.Count > reported) return Off();

        CheckResult(model, description, schema!, model.Location, diagnostics);

        if (columns.Count == 0) return Invalid("its statement returns no column");

        return model with {
            Columns = columns.ToEquatableArray(),
            GeneratedProperties = properties.ToEquatableArray(),
            SelectSql = "SELECT " + string.Join(", ", columns.Select(static c => c.SqlName)) + " FROM " + model.TableName,
            HasKey = false,
            Diagnostics = diagnostics.ToEquatableArray()
        };

        SqlRecordModel Invalid(string problem) {
            diagnostics.Add(DiagnosticInfo.Create(RowStatementInvalid, model.Location, model.TypeFqn, problem));
            return Off();
        }

        // A record that declares nothing has no mapper until its description exists.
        SqlRecordModel Keep() {
            return model.Columns.Count == 0 ? Off() : model with { Diagnostics = diagnostics.ToEquatableArray() };
        }

        SqlRecordModel Off() {
            return model with { Emit = false, EmitSelfMapping = false, Diagnostics = diagnostics.ToEquatableArray() };
        }
    }
}
