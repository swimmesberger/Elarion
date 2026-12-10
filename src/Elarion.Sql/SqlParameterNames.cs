using System.Text;

namespace Elarion.Sql;

/// <summary>
/// The name of the parameter that binds a column's value, from the column as SQL text names it (ADR-0185): the
/// column's real spelling, out of its double quotes, with every character that is not a letter, a digit or an underscore
/// written as an underscore. The SQL record generator names the parameters of its statements by the same rule, so a
/// statement composed at run time from a record's column names binds the parameters the generated binders add.
/// </summary>
internal static class SqlParameterNames {
    /// <summary>The parameter name for the column <paramref name="column"/>, which is <c>name</c> or <c>"Name"</c>.</summary>
    public static string Of(string column) {
        var plain = true;
        foreach (var c in column)
            if (!(char.IsLetterOrDigit(c) || c == '_')) {
                plain = false;
                break;
            }

        if (plain) return column;

        var name = column.Length >= 2 && column[0] == '"' && column[^1] == '"'
            ? column[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal)
            : column;
        var builder = new StringBuilder(name.Length);
        foreach (var c in name) builder.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
        return builder.ToString();
    }
}
