using System.Text;
using Elarion.Generators;

namespace Elarion.Sql.Generators;

/// <summary>
/// Declared queries in a statement batch (ADR-0263, spec 0103): the body of a <c>[SqlQuery]</c> method that takes a
/// <c>SqlBatch</c> first. It sends nothing. The values, and with them the query variant, are taken when it is called; the
/// command is created when the batch runs, because the form of its text and its parameters depend on the provider.
/// </summary>
public sealed partial class SqlRecordMapperGenerator {
    private static StringBuilder BatchQueryBody(DeclaredQueryModel query, string accessibility, string signature,
        string batch) {
        var values = query.Parameters.Where(static p => p.Role == QueryParameterRole.Value).ToList();
        var body = new StringBuilder();
        body.AppendLine($$"""
                          /// <summary>The declared query (ADR-0194), added to the batch (spec 0103).</summary>
                          {{accessibility}}static partial {{query.ReturnTypeFqn}} {{query.Name}}({{signature}}) {
                          """);
        AppendQueryValues(body, query, values, "    ");
        if (query.Variants.Count > 0) {
            AppendVariantTexts(body, query, values, "    ");
        }
        else {
            body.AppendLine($"    const string __named = {SourceLiterals.String(query.NamedText)};");
            body.AppendLine($"    const string __positional = {SourceLiterals.String(query.PositionalText)};");
        }

        var answer = query.Answer;
        var reads = answer.Shape is not (QueryAnswerShape.None or QueryAnswerShape.RowsChanged);
        body.AppendLine($$"""
                              return global::Elarion.Sql.SqlDeclaredQueries.AddToBatch{{(reads ? "<" + answer.ResultFqn + ">" : "")}}({{Escape(batch)}}, __named,
                                  __connection => {
                          """);
        if (ArrayRequirement(query) is { } requirement) body.AppendLine("            " + requirement);
        AppendCommand(body, query, values, "", "            ");
        body.AppendLine(reads ? "        }," : "        });");
        // A value or a row answered as T is never null once read, as on the session; the reader's type says it may be.
        if (reads)
            body.AppendLine($"        static (__result, __cancellation) => {QueryRead(query, "__result", "__cancellation")}!);");

        AppendBinders(body, query, values);
        body.AppendLine("}");
        return body;
    }
}
