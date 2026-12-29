using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Abstractions.Auditing;

namespace Elarion.Auditing.PostgreSql.Operations;

/// <summary>
/// The file of <c>auditTrail.export</c> (spec 0164, FR-019 to FR-021): one line per entry, oldest first, with the changes and
/// the details as JSON in a column each. Written as the entries are read, so its length does not matter.
/// </summary>
internal static class AuditTrailCsv {
    public const string ContentType = "text/csv; charset=utf-8";

    private const string Header =
        "id,occurred_at,action,module,user_id,tenant_id,resource,resource_id,parent_resource,parent_resource_id,outcome,"
        + "error_kind,trace_id,changes,details\r\n";

    // A spreadsheet takes a cell that begins with one of these for a formula.
    private static readonly SearchValues<char> FormulaStarts = SearchValues.Create("=+-@\t\r");

    // Where a spreadsheet may begin a cell inside one of ours. In a language that writes a comma in its numbers it splits a
    // .csv at the semicolon, and since a line begins without a quote, no quote after that protects anything.
    private static readonly SearchValues<char> OtherSeparators = SearchValues.Create(";\t\r\n");
    private static readonly SearchValues<char> NeedQuotes = SearchValues.Create(",;\"\t\r\n");

    // The names of the members instead of the numbers the columns hold, and letters as letters: the file is for people.
    private static readonly AuditTrailCsvJsonContext Json = new(new JsonSerializerOptions {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    public static async Task WriteAsync(Stream body, IAsyncEnumerable<AuditRecord> records, CancellationToken cancellationToken) {
        // With a byte-order mark, without which a spreadsheet reads every letter outside ASCII wrong.
        var writer = new StreamWriter(body, new UTF8Encoding(true), 16 * 1024, true);
        await using (writer.ConfigureAwait(false)) {
            await writer.WriteAsync(Header.AsMemory(), cancellationToken).ConfigureAwait(false);
            var line = new StringBuilder(512);
            await foreach (var record in records.WithCancellation(cancellationToken).ConfigureAwait(false)) {
                line.Clear();
                Append(line, record);
                foreach (var chunk in line.GetChunks()) await writer.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void Append(StringBuilder line, AuditRecord record) {
        line.Append(record.Id.ToString()).Append(',').Append(record.OccurredAt.UtcDateTime.ToString("O"));
        Cell(line, record.Action);
        Cell(line, record.Module);
        Cell(line, record.UserId);
        Cell(line, record.TenantId);
        Cell(line, record.ResourceType);
        Cell(line, record.ResourceId);
        Cell(line, record.ParentResourceType);
        Cell(line, record.ParentResourceId);
        Cell(line, record.Outcome.ToString());
        Cell(line, record.ErrorKind);
        Cell(line, record.CorrelationId);
        Cell(line, record.Changes.Count == 0
            ? null
            : JsonCell(JsonSerializer.Serialize(record.Changes, Json.IReadOnlyListAuditChange)));
        Cell(line, record.Details.Count == 0
            ? null
            : JsonCell(JsonSerializer.Serialize(record.Details, Json.IReadOnlyDictionaryStringString)));
        line.Append("\r\n");
    }

    // The same JSON without a character a spreadsheet splits at: a semicolon is in a text only, where it can be escaped, and
    // the serializer escapes a tab and a line break itself.
    private static string JsonCell(string json) {
        return json.Replace(";", "\\u003b", StringComparison.Ordinal);
    }

    private static void Cell(StringBuilder line, string? text) {
        line.Append(',');
        if (string.IsNullOrEmpty(text)) return;

        var guard = FormulaStarts.Contains(text[0]);
        if (!guard && !text.AsSpan().ContainsAny(NeedQuotes)) {
            line.Append(text);
            return;
        }

        line.Append('"');
        if (guard) line.Append('\'');
        foreach (var letter in text) {
            line.Append(letter);
            if (letter == '"') line.Append('"');
            // Whatever comes next: a quote before the formula would not keep a spreadsheet from it.
            else if (OtherSeparators.Contains(letter)) line.Append('\'');
        }

        line.Append('"');
    }
}

/// <summary>The JSON of the two columns that hold more than a text.</summary>
[JsonSerializable(typeof(IReadOnlyList<AuditChange>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
internal sealed partial class AuditTrailCsvJsonContext : JsonSerializerContext;
