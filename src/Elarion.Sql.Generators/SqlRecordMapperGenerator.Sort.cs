using System.Text;
using Elarion.Generators;

namespace Elarion.Sql.Generators;

// The record's sortable columns (spec 0031, ADR-0158): a static SortBy class on the record's partial with one
// SqlSortColumn<T> per column a list may sort by, the only thing a SqlSortMap<T> accepts. The column name is a constant
// of the build, so a sort key from a request is mapped to a column here and never reaches a statement as text.
public sealed partial class SqlRecordMapperGenerator {
    // The stored types a keyset cursor carries; SqlSortColumn.Of accepts the same.
    private static readonly HashSet<string> SortableReadTypes = [
        "int", "long", "short", "byte", "bool", "decimal", "double", "float", "string", "global::System.Guid",
        "global::System.DateTime", "global::System.DateTimeOffset", "global::System.DateOnly", "global::System.TimeOnly"
    ];

    /// <summary>
    /// Whether a list may sort by the column: not nullable (PostgreSQL and SQLite order <c>NULL</c> at opposite ends,
    /// and a keyset page cannot seek past it), a value stored as one comparable scalar (not JSON, not an array, not a
    /// provider type named by <c>[SqlColumn(TypeName)]</c>, whose parameter needs that type), a type a cursor carries,
    /// and a name the sort may splice.
    /// </summary>
    private static bool IsSortable(ColumnModel column) {
        return column is { IsNullable: false, Kind: ColumnKind.Scalar or ColumnKind.Enum or ColumnKind.EnumText or ColumnKind.Converted }
               && (column.MemberName is null || !column.GroupIsNullable)
               && column.DataTypeName is null
               && column.NpgsqlDbType is null
               && SortableReadTypes.Contains(column.ReadTypeFqn)
               && IsSortIdentifier(column.ColumnName);
    }

    // SqlSortColumn.IsIdentifier's rule: a plain identifier, or a double-quoted one without a quote inside.
    private static bool IsSortIdentifier(string name) {
        if (name.Length == 0) return false;

        if (name[0] == '"') return name.Length > 2 && name[name.Length - 1] == '"' && name.IndexOf('"', 1) == name.Length - 1;

        if (!(IsAsciiLetter(name[0]) || name[0] == '_')) return false;

        foreach (var c in name)
            if (!(IsAsciiLetter(c) || c is >= '0' and <= '9' || c == '_'))
                return false;

        return true;

        static bool IsAsciiLetter(char c) {
            return c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
        }
    }

    private static void EmitSortColumns(StringBuilder builder, SqlRecordModel model) {
        var sortable = model.Columns.Where(IsSortable).ToList();
        if (sortable.Count == 0) return;

        builder.AppendLine($$"""

                                 /// <summary>
                                 /// The columns a list of <see cref="{{model.TypeName}}"/> may sort by, for a <c>SqlSortMap&lt;{{model.TypeName}}&gt;</c>
                                 /// (spec 0031): every column that is not nullable and stores one comparable value.
                                 /// </summary>
                                 public static class SortBy {
                             """);
        foreach (var column in sortable)
            builder.AppendLine($$"""
                                         /// <summary>The column <c>{{column.ColumnName}}</c>.</summary>
                                         public static global::Elarion.Sql.SqlSortColumn<{{model.TypeName}}> {{column.Name}} { get; } =
                                             global::Elarion.Sql.SqlSortColumn.Of<{{model.TypeName}}, {{column.ReadTypeFqn}}>({{SourceLiterals.String(column.ColumnName)}}, static row => {{BindValue(column, "row")}});
                                 """);

        builder.AppendLine("    }");
    }
}
