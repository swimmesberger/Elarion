using Microsoft.Extensions.Options;

namespace Elarion.Blobs.PostgreSql;

/// <summary>
/// Configures the PostgreSQL blob store and its staged-upload store (ADR-0254).
/// </summary>
public sealed class PostgreSqlBlobStoreOptions {
    /// <summary>The default <see cref="ContentRowSize"/>: 1 MiB.</summary>
    public const int DefaultContentRowSize = 1024 * 1024;

    /// <summary>The smallest <see cref="ContentRowSize"/> the store accepts: 1 KiB.</summary>
    public const int MinContentRowSize = 1024;

    /// <summary>The largest <see cref="ContentRowSize"/> the store accepts: 64 MiB.</summary>
    public const int MaxContentRowSize = 64 * 1024 * 1024;

    /// <summary>
    /// The largest number of content bytes the store puts in one row of <c>blob_contents</c>. Defaults to 1 MiB,
    /// between <see cref="MinContentRowSize"/> and <see cref="MaxContentRowSize"/>.
    /// </summary>
    /// <remarks>
    /// A save and an append hold one row of content in memory at a time, and so does the database server process that
    /// writes or reads it, so the row size bounds the memory of a transfer whatever the size of the blob. Smaller rows
    /// cost more statements and index entries per byte. Changing it affects only content written afterwards: rows
    /// already stored keep their size, and a blob may mix row sizes, since every row records its byte offset. A stored
    /// row larger than the setting is read in pieces of at most this size.
    /// </remarks>
    public int ContentRowSize { get; set; } = DefaultContentRowSize;
}

/// <summary>Refuses a <see cref="PostgreSqlBlobStoreOptions.ContentRowSize"/> outside its range when the options are built.</summary>
internal sealed class PostgreSqlBlobStoreOptionsValidator : IValidateOptions<PostgreSqlBlobStoreOptions> {
    public ValidateOptionsResult Validate(string? name, PostgreSqlBlobStoreOptions options) {
        return options.ContentRowSize is < PostgreSqlBlobStoreOptions.MinContentRowSize
            or > PostgreSqlBlobStoreOptions.MaxContentRowSize
            ? ValidateOptionsResult.Fail(
                $"{nameof(PostgreSqlBlobStoreOptions)}.{nameof(PostgreSqlBlobStoreOptions.ContentRowSize)} is " +
                $"{options.ContentRowSize}; it must be between {PostgreSqlBlobStoreOptions.MinContentRowSize} and " +
                $"{PostgreSqlBlobStoreOptions.MaxContentRowSize} bytes.")
            : ValidateOptionsResult.Success;
    }
}
