using System.ComponentModel;

namespace Elarion.Sql;

/// <summary>
/// A column a <see cref="SqlRecordAttribute">[SqlRecord]</see> maps, as <see cref="ISqlRecord{TSelf}.MappedColumns"/> lists
/// it (ADR-0288): its name and what the statements do with it. For a statement composed over a record known only as a type
/// argument, such as the user and role types an application brings to a framework store; an application names the columns of
/// its own records with their column tokens (<see cref="SqlColumn{TRecord}"/>).
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlMappedColumn {
    /// <summary>Describes a column; for generated code.</summary>
    /// <param name="name">The column as SQL text names it, quoted where its spelling needs it (ADR-0185).</param>
    /// <param name="isKey">Whether it is marked <see cref="SqlKeyAttribute">[SqlKey]</see>.</param>
    /// <param name="isGenerated">Whether it is marked <see cref="SqlGeneratedAttribute">[SqlGenerated]</see>.</param>
    /// <param name="isVersion">Whether it is marked <see cref="SqlVersionAttribute">[SqlVersion]</see>.</param>
    public SqlMappedColumn(string name, bool isKey, bool isGenerated, bool isVersion) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
        Parameter = SqlParameterNames.Of(name);
        IsKey = isKey;
        IsGenerated = isGenerated;
        IsVersion = isVersion;
    }

    /// <summary>The column as SQL text names it.</summary>
    public string Name { get; }

    /// <summary>The name of the parameter <see cref="ISqlRowMapper{T}.BindParameters"/> binds the column's value to.</summary>
    public string Parameter { get; }

    /// <summary>Whether it is part of the record's key.</summary>
    public bool IsKey { get; }

    /// <summary>Whether the database assigns it, so that no write sends it.</summary>
    public bool IsGenerated { get; }

    /// <summary>Whether it is the record's version; a write increments one that is not <see cref="IsGenerated"/>.</summary>
    public bool IsVersion { get; }
}
