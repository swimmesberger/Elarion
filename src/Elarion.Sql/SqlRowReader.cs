using System.Data.Common;
using System.Runtime.CompilerServices;

namespace Elarion.Sql;

/// <summary>
/// Reads at most one row of a result through a mapper: the reading part the session's methods and a
/// <see cref="SqlBatch"/> share, so both answer the same.
/// </summary>
internal static class SqlRowReader {
    /// <summary>The first row, or <see langword="default"/> when there is none.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<T?> ReadFirstOrDefaultAsync<T>(
        DbDataReader reader, ISqlRowMapper<T> mapper, CancellationToken cancellationToken) {
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? mapper.Read(reader) : default;
    }

    /// <summary>The single row, or <see langword="default"/> when there is none; a second row throws.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<T?> ReadSingleOrDefaultAsync<T>(
        DbDataReader reader, ISqlRowMapper<T> mapper, CancellationToken cancellationToken) {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return default;

        var result = mapper.Read(reader);
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The query returned more than one row but a single row was expected.");

        return result;
    }
}
