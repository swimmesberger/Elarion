using Npgsql;
using NpgsqlTypes;

namespace Elarion.EntityFrameworkCore.BulkOperations;

/// <summary>
/// One column of the statement over arrays: allocates the column's array for a call and fills it from the rows,
/// with the provider value the COPY writer of the same column would write.
/// </summary>
internal abstract class BulkArrayColumn<TEntity> where TEntity : class {
    /// <summary>An array of <paramref name="count"/> elements for one call.</summary>
    public abstract BulkArrayColumnValues<TEntity> Allocate(int count);
}

/// <summary>The array of one column for one call.</summary>
internal abstract class BulkArrayColumnValues<TEntity> where TEntity : class {
    /// <summary>Stores the column's value of <paramref name="entity"/> at <paramref name="index"/>.</summary>
    public abstract void Set(int index, TEntity entity);

    /// <summary>The positional parameter that sends the array, typed as an array of the column's type.</summary>
    public abstract NpgsqlParameter ToParameter();
}

/// <summary>
/// A column whose provider values are of type <typeparamref name="TElement"/>, typed as the COPY writer types it:
/// by the element's <see cref="NpgsqlDbType"/> when the mapping has one, else by the array's type name.
/// </summary>
internal sealed class BulkArrayColumn<TEntity, TElement>(
    Func<TEntity, TElement> read,
    NpgsqlDbType? elementType,
    string? arrayTypeName)
    : BulkArrayColumn<TEntity>
    where TEntity : class {
    public override BulkArrayColumnValues<TEntity> Allocate(int count) {
        return new Values(new TElement[count], this);
    }

    private sealed class Values(TElement[] values, BulkArrayColumn<TEntity, TElement> column)
        : BulkArrayColumnValues<TEntity> {
        public override void Set(int index, TEntity entity) {
            values[index] = column.Read(entity);
        }

        public override NpgsqlParameter ToParameter() {
            var parameter = new NpgsqlParameter<TElement[]> { TypedValue = values };
            if (column.ElementType is { } type) parameter.NpgsqlDbType = NpgsqlDbType.Array | type;
            else parameter.DataTypeName = column.ArrayTypeName;
            return parameter;
        }
    }

    private Func<TEntity, TElement> Read => read;

    private NpgsqlDbType? ElementType => elementType;

    private string? ArrayTypeName => arrayTypeName;
}
