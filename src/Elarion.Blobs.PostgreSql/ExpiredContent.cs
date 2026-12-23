using Elarion.Sql;

namespace Elarion.Blobs.PostgreSql;

/// <summary>
/// One entry of a garbage collection batch: an expired blob or staged upload and the bytes its content rows hold. A
/// result shape of the collectors' queries, not a table.
/// </summary>
[SqlRecord("expired_content")]
internal sealed partial record ExpiredContentRow {
    /// <summary>The id of the blob or the upload.</summary>
    public required string Id { get; init; }

    /// <summary>The bytes that are deleted with it.</summary>
    public long Size { get; init; }
}

/// <summary>Divides a garbage collection batch into deletes that each take a short time.</summary>
internal static class ExpiredContent {
    /// <summary>
    /// The content one statement deletes, and with no transaction open one transaction: 64 MiB, a fraction of a second.
    /// Much smaller parts would pay a commit for little content.
    /// </summary>
    public const long BytesPerDelete = 64L * 1024 * 1024;

    /// <summary>
    /// Deletes <paramref name="batch"/> in its order, as many entries at once as hold <see cref="BytesPerDelete"/>
    /// together, and an entry that holds more by itself. What one <paramref name="delete"/> did stays when a later one
    /// is cancelled or fails.
    /// </summary>
    /// <param name="batch">The expired entries.</param>
    /// <param name="delete">
    /// Deletes the entries with these ids that are still expired, and answers how many: one may have been committed or
    /// collected since the batch was read.
    /// </param>
    /// <returns>The number of entries deleted.</returns>
    public static async Task<int> DeleteInPartsAsync(
        List<ExpiredContentRow> batch,
        Func<SqlArray, Task<int>> delete) {
        var deleted = 0;
        for (var start = 0; start < batch.Count;) {
            var end = start + 1;
            for (var bytes = batch[start].Size; end < batch.Count && bytes + batch[end].Size <= BytesPerDelete; end++)
                bytes += batch[end].Size;

            var ids = batch[start..end].ConvertAll(entry => entry.Id).ToArray();
            deleted += await delete(SqlArray.Of(ids)).ConfigureAwait(false);
            start = end;
        }

        return deleted;
    }
}
