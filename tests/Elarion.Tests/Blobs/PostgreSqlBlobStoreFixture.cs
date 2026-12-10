using Elarion.Blobs;
using Elarion.Blobs.PostgreSql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Elarion.Tests.Blobs;

/// <summary>
/// The PostgreSQL blob suites' fixture (ADR-0145): the blob store, its lifecycle and the staged-upload store on the SQL
/// session, in both hosts they must work in unchanged, on databases whose tables the two migration streams created.
/// </summary>
public sealed class PostgreSqlBlobStoreFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddElarionPostgreSqlStagedUploads();
    }
}

/// <summary>What the PostgreSQL blob suites write and read.</summary>
internal static class BlobTestContent {
    public static BlobUploadRequest NewRequest(string? container = null, string name = "blob.bin") {
        return new BlobUploadRequest {
            Container = container ?? $"c-{Guid.NewGuid():N}",
            Name = name,
            ContentType = "application/octet-stream"
        };
    }

    public static BlobUploadRequest NewPendingRequest(DateTimeOffset expiresAt) {
        return NewRequest() with { InitialState = BlobLifecycleState.Pending, ExpiresAt = expiresAt };
    }

    public static byte[] Bytes(int count) {
        var bytes = new byte[count];
        for (var i = 0; i < count; i++) bytes[i] = (byte)(i % 251);

        return bytes;
    }

    public static string Sha256(byte[] content) {
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));
    }

    public static async Task<byte[]> ReadAllAsync(BlobDownload download, CancellationToken cancellationToken) {
        using var memory = new MemoryStream();
        await download.Content.CopyToAsync(memory, cancellationToken);
        return memory.ToArray();
    }

    /// <summary>The number of content rows of <paramref name="blobId"/>, read past the store.</summary>
    public static Task<long> ContentRowCountAsync(StoreTestHost host, string blobId) {
        return host.ScalarAsync<long>("SELECT count(*) FROM blob_contents WHERE blob_id = $1", blobId);
    }

    /// <summary>The lifecycle state of <paramref name="blobId"/>, read past the store; -1 when the row is missing.</summary>
    public static async Task<int> StateAsync(StoreTestHost host, string blobId) {
        return await host.ScalarAsync<int?>("SELECT state FROM stored_blobs WHERE id = $1", blobId) ?? -1;
    }

    /// <summary>The garbage-collection deadline of <paramref name="blobId"/>, read past the store.</summary>
    public static async Task<DateTimeOffset?> ExpiresAtAsync(StoreTestHost host, string blobId) {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT expires_at FROM stored_blobs WHERE id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = blobId });
        return await command.ExecuteScalarAsync() is DateTime value ? new DateTimeOffset(value) : null;
    }

    /// <summary>Whether a metadata row of <paramref name="request"/>'s container and name exists, read past the store.</summary>
    public static async Task<bool> ExistsByNameAsync(StoreTestHost host, BlobUploadRequest request) {
        return await host.ScalarAsync<long>(
            "SELECT count(*) FROM stored_blobs WHERE container = $1 AND name = $2", request.Container,
            request.Name) > 0;
    }
}

/// <summary>A forward-only, non-seekable wrapper, so the store exercises its buffer-to-measure and hinted paths.</summary>
internal sealed class NonSeekableStream(Stream inner) : Stream {
    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) {
        return inner.Read(buffer, offset, count);
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
        return inner.ReadAsync(buffer, cancellationToken);
    }

    public override void Flush() {
    }

    public override long Seek(long offset, SeekOrigin origin) {
        throw new NotSupportedException();
    }

    public override void SetLength(long value) {
        throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) {
        throw new NotSupportedException();
    }
}
