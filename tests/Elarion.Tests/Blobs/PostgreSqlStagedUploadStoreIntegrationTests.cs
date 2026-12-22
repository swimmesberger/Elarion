using AwesomeAssertions;
using Elarion.Blobs;
using Elarion.Tests.Infrastructure;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Blobs;

/// <summary>
/// Integration tests for the durable PostgreSQL staged-upload store on the SQL session (ADR-0145), in both hosts: staged
/// bytes accumulate across appends and, on explicit completion, become a pending blob; offsets are enforced; deferred
/// lengths seal at completion; expired sessions are reclaimed. Skips when Docker is unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlStagedUploadStoreIntegrationTests(PostgreSqlBlobStoreFixture fixture)
    : IClassFixture<PostgreSqlBlobStoreFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CreateAppendComplete_ProducesPendingBlobWithContent(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IStagedUploadStore>();
        var payload = new byte[] { 10, 20, 30, 40, 50 };

        var created = await store.CreateAsync(NewCreation(payload.Length), Ct);
        created.Offset.Should().Be(0);

        var appended = await store.AppendAsync(created.Id, 0, new MemoryStream(payload), Ct);
        appended.Offset.Should().Be(5);
        appended.BlobRef.Should().BeNull();

        var completed = await store.CompleteAsync(created.Id, NewCompletion(), Ct);

        completed.BlobRef.Should().NotBeNull();
        var blobStore = scope.Get<IBlobStore>();
        (await blobStore.ReadAllBytesAsync(completed.BlobRef!.Value, Ct)).Should().Equal(payload);
        (await blobStore.GetMetadataAsync(completed.BlobRef!.Value, Ct))!.State
            .Should().Be(BlobLifecycleState.Pending);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task ResumableAppend_TwoChunks_AcrossScopes_Completes(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        string uploadId;
        await using (var first = host.CreateScope()) {
            var store = first.Get<IStagedUploadStore>();
            uploadId = (await store.CreateAsync(NewCreation(6), Ct)).Id;
            (await store.AppendAsync(uploadId, 0, new MemoryStream([1, 2, 3]), Ct)).Offset.Should().Be(3);
        }

        // A later request (or another node) resumes the session where the first left off.
        await using var second = host.CreateScope();
        var resumed = second.Get<IStagedUploadStore>();
        (await resumed.GetAsync(uploadId, Ct))!.Offset.Should().Be(3);
        await resumed.AppendAsync(uploadId, 3, new MemoryStream([4, 5, 6]), Ct);
        var completed = await resumed.CompleteAsync(uploadId, NewCompletion(), Ct);
        completed.BlobRef.Should().NotBeNull();
        (await second.Get<IBlobStore>().ReadAllBytesAsync(completed.BlobRef!.Value, Ct))
            .Should().Equal([1, 2, 3, 4, 5, 6]);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CompleteAsync_ZeroLength_ProducesEmptyBlobWithoutAppend(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IStagedUploadStore>();

        var created = await store.CreateAsync(NewCreation(0), Ct);
        var completed = await store.CompleteAsync(created.Id, NewCompletion(), Ct);

        completed.BlobRef.Should().NotBeNull();
        (await scope.Get<IBlobStore>().ReadAllBytesAsync(completed.BlobRef!.Value, Ct)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task DeferredLength_SealsAtReceivedBytes(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IStagedUploadStore>();

        var created = await store.CreateAsync(NewCreation(null), Ct);
        created.Length.Should().BeNull();

        await store.AppendAsync(created.Id, 0, new MemoryStream([1, 2, 3]), Ct);
        await store.AppendAsync(created.Id, 3, new MemoryStream([4, 5]), Ct);
        var completed = await store.CompleteAsync(created.Id, NewCompletion(), Ct);

        completed.Length.Should().Be(5);
        (await scope.Get<IBlobStore>().ReadAllBytesAsync(completed.BlobRef!.Value, Ct)).Should().Equal([1, 2, 3, 4, 5]);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task AppendAsync_WrongOffset_Throws(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IStagedUploadStore>();
        var created = await store.CreateAsync(NewCreation(4), Ct);

        var act = async () => await store.AppendAsync(created.Id, 2, new MemoryStream([1, 2]), Ct);

        await act.Should().ThrowAsync<StagedUploadConflictException>();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CompleteAsync_BeforeDeclaredLengthReached_Throws(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IStagedUploadStore>();
        var created = await store.CreateAsync(NewCreation(4), Ct);
        await store.AppendAsync(created.Id, 0, new MemoryStream([1, 2]), Ct);

        var act = async () => await store.CompleteAsync(created.Id, NewCompletion(), Ct);

        await act.Should().ThrowAsync<StagedUploadConflictException>();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CompleteAsync_IsIdempotent(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IStagedUploadStore>();
        var created = await store.CreateAsync(NewCreation(2), Ct);
        await store.AppendAsync(created.Id, 0, new MemoryStream([1, 2]), Ct);

        var first = await store.CompleteAsync(created.Id, NewCompletion(), Ct);
        var second = await store.CompleteAsync(created.Id, NewCompletion(), Ct);

        second.BlobRef.Should().Be(first.BlobRef);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task DeleteExpiredAsync_RemovesIncompleteOnly(StoreHost kind) {
        // A database of its own: the sweep reaches every expired session, not only this test's.
        await using var host = await fixture.CreateHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IStagedUploadStore>();

        // An already-expired incomplete session, and a completed one within its retention window.
        var incomplete = await store.CreateAsync(
            NewCreation(8) with { ExpiresAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1) }, Ct);
        var willComplete = await store.CreateAsync(NewCreation(2), Ct);
        await store.AppendAsync(willComplete.Id, 0, new MemoryStream([1, 2]), Ct);
        (await store.CompleteAsync(willComplete.Id, NewCompletion(), Ct)).BlobRef.Should().NotBeNull();

        var deleted = await store.DeleteExpiredAsync(DateTimeOffset.UtcNow, 100, Ct);

        deleted.Should().Be(1);
        (await store.GetAsync(incomplete.Id, Ct)).Should().BeNull();
        (await store.GetAsync(willComplete.Id, Ct)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CompleteAsync_StampsBlobIdRetentionAndHandsTheRowsToTheBlobAtomically(StoreHost kind) {
        // Completion writes the pending blob and stamps the session's blob_id in one transaction, so a completed
        // session always carries its blob reference, plus the retention deadline it is later reaped by; the staged
        // rows now belong to the blob.
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IStagedUploadStore>();
        var created = await store.CreateAsync(NewCreation(3), Ct);
        await store.AppendAsync(created.Id, 0, new MemoryStream([1, 2, 3]), Ct);
        var retention = DateTimeOffset.UtcNow + TimeSpan.FromHours(2);

        var completed = await store.CompleteAsync(created.Id, NewCompletion() with { SessionExpiresAt = retention }, Ct);
        completed.BlobRef.Should().NotBeNull();

        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            """
            SELECT blob_id, (SELECT count(*) FROM blob_contents WHERE upload_id = $1), expires_at
            FROM staged_uploads WHERE id = $1
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = created.Id });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).Should().BeTrue();
        reader.GetString(0).Should().Be(completed.BlobRef!.Value.Value);
        // The session holds no rows any more: they belong to the blob.
        reader.GetInt64(1).Should().Be(0);
        // timestamptz keeps microsecond precision; a tick-precision DateTimeOffset loses its last digit on the round
        // trip, so compare within the truncation rather than for exact equality.
        reader.GetFieldValue<DateTimeOffset>(2).Should().BeCloseTo(retention, TimeSpan.FromMilliseconds(1));
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task DeleteExpiredAsync_ReapsCompletedSessionPastRetention(StoreHost kind) {
        // Completed session rows are garbage-collected once past their retention window, so the staging table does
        // not grow unbounded.
        await using var host = await fixture.CreateHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IStagedUploadStore>();

        var willComplete = await store.CreateAsync(NewCreation(2), Ct);
        await store.AppendAsync(willComplete.Id, 0, new MemoryStream([1, 2]), Ct);
        // An already-elapsed retention makes the freshly completed session immediately eligible.
        await store.CompleteAsync(
            willComplete.Id,
            NewCompletion() with { SessionExpiresAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1) },
            Ct);

        (await store.DeleteExpiredAsync(DateTimeOffset.UtcNow, 100, Ct)).Should().Be(1);
        (await store.GetAsync(willComplete.Id, Ct)).Should().BeNull();
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task CompleteAsync_RecordsOwnerIdOnBlob(StoreHost kind) {
        var host = await fixture.GetHostAsync(kind);
        await using var scope = host.CreateScope();
        var store = scope.Get<IStagedUploadStore>();
        var created = await store.CreateAsync(NewCreation(2), Ct);
        await store.AppendAsync(created.Id, 0, new MemoryStream([1, 2]), Ct);

        var completed = await store.CompleteAsync(created.Id, NewCompletion(), Ct);

        (await scope.Get<IBlobStore>().GetMetadataAsync(completed.BlobRef!.Value, Ct))!.OwnerId.Should().Be("user-1");
    }

    internal static StagedUploadCreation NewCreation(long? length) {
        return new StagedUploadCreation {
            Container = $"c-{Guid.NewGuid():N}",
            Name = $"user-1/{Guid.NewGuid():N}/file.bin",
            Length = length,
            ContentType = "application/octet-stream",
            OwnerId = "user-1",
            ExpiresAt = DateTimeOffset.UtcNow + TimeSpan.FromHours(24)
        };
    }

    internal static StagedUploadCompletion NewCompletion() {
        return new StagedUploadCompletion {
            SessionExpiresAt = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
            BlobExpiresAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(30)
        };
    }
}
