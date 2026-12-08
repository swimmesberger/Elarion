using System.Text;
using Elarion.Generators;

namespace Elarion.Sql.Generators;

// Binary COPY of a record (ADR-0174): under the Npgsql provider the mapper gets a writer that streams rows through
// NpgsqlBinaryImporter, one typed write per column that is not [SqlGenerated], without reflection.
public sealed partial class SqlRecordMapperGenerator {
    /// <summary>The <c>COPY … FROM STDIN (FORMAT BINARY)</c> of the columns that are not [SqlGenerated].</summary>
    private static string CopySql(SqlRecordModel model) {
        var written = model.Columns.Where(static column => !column.IsGenerated).Select(static column => column.ColumnName);
        return $"COPY {model.TableName} ({string.Join(", ", written)}) FROM STDIN (FORMAT BINARY)";
    }

    /// <summary>The mapper's COPY text, its writer and the instance method that writes the rows.</summary>
    private static void EmitCopyMembers(StringBuilder builder, SqlRecordModel model, SqlProviderKind provider) {
        if (provider != SqlProviderKind.Npgsql) return;

        var written = model.Columns.Where(static column => !column.IsGenerated).ToList();
        if (written.Count == 0) return;

        var type = model.TypeFqn;
        builder.AppendLine($$"""

                                 /// <summary>The binary COPY of every column that is not [SqlGenerated], in the order <see cref="CopyRowsAsync"/> writes them (ADR-0174).</summary>
                                 public const string CopyIn = {{SourceLiterals.String(CopySql(model))}};

                                 /// <summary>The writer <c>CopyInAsync</c> uses on a PostgreSQL connection.</summary>
                                 public static global::Elarion.Sql.SqlCopyIn<{{type}}> Copy { get; } = new CopyWriter();

                                 private sealed class CopyWriter : global::Elarion.Sql.SqlCopyIn<{{type}}> {
                                     public override bool CanCopy(global::System.Data.Common.DbConnection connection) =>
                                         connection is global::Npgsql.NpgsqlConnection;

                                     public override global::System.Threading.Tasks.ValueTask<long> CopyAsync(
                                         global::System.Data.Common.DbConnection connection,
                                         global::System.Collections.Generic.IEnumerable<{{type}}> rows,
                                         global::System.Threading.CancellationToken cancellationToken) =>
                                         Instance.CopyRowsAsync((global::Npgsql.NpgsqlConnection)connection, rows, cancellationToken);
                                 }

                                 /// <summary>Copies <paramref name="rows"/> with binary COPY on the open <paramref name="connection"/>, in its transaction.</summary>
                                 public async global::System.Threading.Tasks.ValueTask<long> CopyRowsAsync(
                                     global::Npgsql.NpgsqlConnection connection,
                                     global::System.Collections.Generic.IEnumerable<{{type}}> rows,
                                     global::System.Threading.CancellationToken cancellationToken) {
                                     var importer = await connection.BeginBinaryImportAsync(CopyIn, cancellationToken).ConfigureAwait(false);
                                     await using (global::System.Threading.Tasks.TaskAsyncEnumerableExtensions.ConfigureAwait(importer, false)) {
                                         foreach (var row in rows) {
                                             await importer.StartRowAsync(cancellationToken).ConfigureAwait(false);
                             """);
        foreach (var column in written) builder.AppendLine(CopyWrite(column));

        builder.AppendLine("""
                                       }

                                       return (long)await importer.CompleteAsync(cancellationToken).ConfigureAwait(false);
                                   }
                               }
                           """);
    }

    /// <summary>The statement that writes one column of <c>row</c>: its provider value with its PostgreSQL type, or NULL.</summary>
    private static string CopyWrite(ColumnModel column) {
        const string indent = "                ";
        const string done = ".ConfigureAwait(false);";
        var typed = CopyType(column);
        string Write(string value) => $"await importer.WriteAsync({value}{typed}, cancellationToken){done}";
        const string writeNull = "await importer.WriteNullAsync(cancellationToken)" + done;

        var property = "row." + column.PropertyName;
        string access;
        var nullChecks = new List<string>();
        if (column.MemberName is null) {
            access = property;
        }
        else if (column.GroupIsNullable) {
            nullChecks.Add($"{property} is null");
            access = column.GroupIsValueType ? $"{property}.Value.{column.MemberName}" : $"{property}!.{column.MemberName}";
        }
        else {
            access = $"{property}.{column.MemberName}";
        }

        if (column.IsNullable) {
            nullChecks.Add($"{access} is null");
            if (column.IsValueType) access += ".Value";
        }

        var write = Write(ToProvider(column, access));
        return nullChecks.Count == 0
            ? indent + write
            : $"{indent}if ({string.Join(" || ", nullChecks)}) {writeNull}\n{indent}else {write}";
    }

    /// <summary>
    /// The PostgreSQL type a column is written with: the one its parameter binds with, else its type in the schema
    /// snapshot, else none, and Npgsql writes the value's default type. Binary COPY sends the value's bytes as they
    /// are, so an <c>int</c> written to a <c>bigint</c> column needs the column's type.
    /// </summary>
    private static string CopyType(ColumnModel column) {
        if (column.DataTypeName is { } dataTypeName) return ", " + SourceLiterals.String(dataTypeName);

        if (column.NpgsqlDbType is { } npgsqlDbType) return ", global::NpgsqlTypes.NpgsqlDbType." + npgsqlDbType;

        return column.SnapshotType is { } snapshotType ? ", " + SourceLiterals.String(snapshotType) : "";
    }

    /// <summary>The PostgreSQL types of the record's columns from the snapshot, for the COPY writer.</summary>
    private static List<ColumnModel> WithSnapshotTypes(
        List<ColumnModel> columns, SchemaModel schema, SchemaTableModel table, SqlProviderKind provider) {
        if (!schema.IsPostgreSql || provider != SqlProviderKind.Npgsql) return columns;

        return [
            .. columns.Select(column => table.FindColumn(column.ColumnName) is { } target
                                        && (MapSchemaType(schema, target.Type, provider) is not null
                                            || schema.FindEnum(target.Type) is not null)
                ? column with { SnapshotType = target.Type }
                : column)
        ];
    }
}
