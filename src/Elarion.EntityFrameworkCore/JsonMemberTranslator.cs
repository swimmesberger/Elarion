using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;

namespace Elarion.EntityFrameworkCore;

/// <summary>Hands EF Core the <see cref="JsonMemberTranslator"/> for the context's provider.</summary>
internal sealed class JsonMemberTranslatorPlugin : IMethodCallTranslatorPlugin {
    public JsonMemberTranslatorPlugin(
        ISqlExpressionFactory sqlExpressionFactory,
        IRelationalTypeMappingSource typeMappingSource,
        IDbContextOptions options,
        IEnumerable<IDatabaseProvider> databaseProviders) {
        // The provider configured on these options, as DatabaseFacade.ProviderName finds it. Matched by name, so this
        // package references no provider.
        var provider = databaseProviders.FirstOrDefault(candidate => candidate.IsConfigured(options))?.Name;
        Translators = [new JsonMemberTranslator(sqlExpressionFactory, typeMappingSource, provider)];
    }

    public IEnumerable<IMethodCallTranslator> Translators { get; }
}

/// <summary>
/// Translates the four <see cref="JsonMember"/> reads to PostgreSQL. Each reads the member's text with
/// <c>jsonb_extract_path_text</c> and keeps the in-memory rules: the column must hold an object (on an array PostgreSQL
/// would read a member named <c>0</c> as the first element), and a number or a date is cast only inside a <c>CASE</c>
/// whose test proved the text reads as one, so the cast cannot raise. The tests use no function that raises, so the
/// order PostgreSQL evaluates them in does not matter.
/// </summary>
internal sealed class JsonMemberTranslator(
    ISqlExpressionFactory sql,
    IRelationalTypeMappingSource typeMappingSource,
    string? providerName) : IMethodCallTranslator {
    internal const string PostgreSqlProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";

    public SqlExpression? Translate(
        SqlExpression? instance,
        MethodInfo method,
        IReadOnlyList<SqlExpression> arguments,
        IDiagnosticsLogger<DbLoggerCategory.Query> logger) {
        if (method.DeclaringType != typeof(JsonMember)) return null;

        if (!string.Equals(providerName, PostgreSqlProvider, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"JsonMember.{method.Name} needs PostgreSQL, but this context uses the provider "
                + $"'{providerName ?? "(none)"}'. JsonMember translates only for {PostgreSqlProvider}: read the "
                + "member in the application on another database, or keep the value in a column of its own.");

        var text = Mapping(typeof(string));
        var json = JsonArgument(method, arguments[0]);
        var member = sql.ApplyDefaultTypeMapping(arguments[1]);

        var isObject = sql.Equal(
            sql.Function("jsonb_typeof", [json], nullable: true, argumentsPropagateNullability: [true], typeof(string),
                text),
            sql.Constant("object", text));
        var memberText = sql.Function("jsonb_extract_path_text", [json, member], nullable: true,
            argumentsPropagateNullability: [true, true], typeof(string), text);

        return method.Name switch {
            nameof(JsonMember.Text) => TranslateText(json, member, isObject, memberText),
            nameof(JsonMember.Number) => TranslateNumber(isObject, memberText),
            nameof(JsonMember.Date) => TranslateDate(isObject, memberText),
            nameof(JsonMember.Boolean) => TranslateBoolean(isObject, memberText),
            _ => null
        };
    }

    // CASE WHEN jsonb_typeof(json) = 'object' AND jsonb_typeof(jsonb_extract_path(json, member)) IN ('string', 'number',
    // 'boolean') THEN jsonb_extract_path_text(json, member) END: an object or an array member is no text, as in memory.
    private SqlExpression TranslateText(SqlExpression json, SqlExpression member, SqlExpression isObject,
        SqlExpression memberText) {
        var text = Mapping(typeof(string));
        var memberValue = sql.Function("jsonb_extract_path", [json, member], nullable: true,
            argumentsPropagateNullability: [true, true], typeof(string), json.TypeMapping);
        var memberType = sql.Function("jsonb_typeof", [memberValue], nullable: true,
            argumentsPropagateNullability: [true], typeof(string), text);
        var isScalar = sql.In(memberType,
            [sql.Constant("string", text), sql.Constant("number", text), sql.Constant("boolean", text)]);

        return sql.Case([new CaseWhenClause(sql.AndAlso(isObject, isScalar), memberText)], elseResult: null);
    }

    // CASE WHEN jsonb_typeof(json) = 'object' AND regexp_like(t, '^[+-]?[0-9]+(\.[0-9]+)?$')
    // AND length(translate(t, '+-.', '')) <= 28 THEN t::numeric END
    private SqlExpression TranslateNumber(SqlExpression isObject, SqlExpression memberText) {
        var text = Mapping(typeof(string));
        var digits = sql.Function("length",
            [
                sql.Function("translate", [memberText, sql.Constant("+-.", text), sql.Constant("", text)],
                    nullable: true, argumentsPropagateNullability: [true, false, false], typeof(string), text)
            ],
            nullable: true, argumentsPropagateNullability: [true], typeof(int), Mapping(typeof(int)));
        var test = sql.AndAlso(
            sql.AndAlso(isObject, Matches(memberText, JsonMember.NumberPatternSql)),
            sql.LessThanOrEqual(digits, sql.Constant(JsonMember.MaxNumberDigits, Mapping(typeof(int)))));

        return sql.Case(
            [new CaseWhenClause(test, sql.Convert(memberText, typeof(decimal), Mapping(typeof(decimal))))],
            elseResult: null);
    }

    // CASE WHEN jsonb_typeof(json) = 'object' AND regexp_like(t, '^[0-9]{4}-[0-9]{2}-[0-9]{2}$')
    // AND pg_input_is_valid(t, 'date') THEN t::date END
    private SqlExpression TranslateDate(SqlExpression isObject, SqlExpression memberText) {
        var isDate = sql.Function("pg_input_is_valid", [memberText, sql.Constant("date", Mapping(typeof(string)))],
            nullable: true, argumentsPropagateNullability: [true, false], typeof(bool), Mapping(typeof(bool)));
        var test = sql.AndAlso(sql.AndAlso(isObject, Matches(memberText, JsonMember.DatePatternSql)), isDate);

        return sql.Case(
            [new CaseWhenClause(test, sql.Convert(memberText, typeof(DateOnly), Mapping(typeof(DateOnly))))],
            elseResult: null);
    }

    // CASE WHEN jsonb_typeof(json) = 'object' THEN CASE t WHEN 'true' THEN TRUE WHEN 'false' THEN FALSE END END
    private SqlExpression TranslateBoolean(SqlExpression isObject, SqlExpression memberText) {
        var text = Mapping(typeof(string));
        var boolean = Mapping(typeof(bool));
        var value = sql.Case(memberText,
            [
                new CaseWhenClause(sql.Constant("true", text), sql.Constant(true, boolean)),
                new CaseWhenClause(sql.Constant("false", text), sql.Constant(false, boolean))
            ],
            elseResult: null);

        return sql.Case([new CaseWhenClause(isObject, value)], elseResult: null);
    }

    private SqlExpression Matches(SqlExpression memberText, string pattern) {
        return sql.Function("regexp_like", [memberText, sql.Constant(pattern, Mapping(typeof(string)))],
            nullable: true, argumentsPropagateNullability: [true, false], typeof(bool), Mapping(typeof(bool)));
    }

    /// <summary>
    /// The JSON argument as a <c>jsonb</c> value. A property is used as it is mapped and must be mapped to
    /// <c>jsonb</c>: a <c>json</c> column keeps repeated names and a number's exponent, so it would read differently
    /// from memory, and a <c>text</c> column has no JSON functions. A value of the query's own (a captured string) is
    /// sent as <c>jsonb</c>.
    /// </summary>
    private SqlExpression JsonArgument(MethodInfo method, SqlExpression json) {
        if (json.TypeMapping is null) return sql.ApplyTypeMapping(json, Mapping(typeof(string), "jsonb"));

        if (string.Equals(json.TypeMapping.StoreTypeNameBase, "jsonb", StringComparison.OrdinalIgnoreCase))
            return json;

        throw new InvalidOperationException(
            $"JsonMember.{method.Name} reads a jsonb column, but its JSON argument is mapped to "
            + $"'{json.TypeMapping.StoreType}'. Map the property with HasColumnType(\"jsonb\").");
    }

    private RelationalTypeMapping Mapping(Type clrType, string? storeType = null) {
        return (storeType is null
                   ? typeMappingSource.FindMapping(clrType)
                   : typeMappingSource.FindMapping(clrType, storeType))
               ?? throw new InvalidOperationException(
                   $"The provider '{providerName}' has no type mapping for {storeType ?? clrType.Name}.");
    }
}
