using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.Blobs;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Elarion.Tests.Blobs.BlobTestContent;

namespace Elarion.Tests.Blobs;

/// <summary>
/// <see cref="IUploadedFiles"/> over the real PostgreSQL blob store on the SQL session, in both hosts: it reads what an
/// upload endpoint stored (owner, state, name, content hash), and keeping an upload joins the caller's unit of work, so
/// a rollback leaves it pending.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlUploadedFilesIntegrationTests(PostgreSqlBlobStoreFixture fixture)
    : IClassFixture<PostgreSqlBlobStoreFixture> {
    private static readonly byte[] Csv = "date;amount\n2026-11-01;12.50\n"u8.ToArray();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Open_PendingUploadOfCaller_StreamsTheStoredContent_AndRefusesAnotherUser(StoreHost kind) {
        var shared = await fixture.GetHostAsync(kind);
        var (container, file) = await StageAsync(shared, "user-1");

        await using (var host = CreateUploadsHost(shared, container, "user-1")) {
            await using var scope = host.CreateScope();
            var opened = await scope.Get<IUploadedFiles>()
                .OpenAsync(file, new UploadConstraints { ContentTypes = ["text/csv"] }, Ct);

            opened.IsSuccess.Should().BeTrue();
            await using var content = opened.Value;
            using var buffer = new MemoryStream();
            await content.Content.CopyToAsync(buffer, Ct);
            buffer.ToArray().Should().Equal(Csv);
            content.FileName.Should().Be("statement.csv");
            content.Length.Should().Be(Csv.Length);
            content.ContentSha256.Should().Be(Sha256(Csv));
        }

        await using var other = CreateUploadsHost(shared, container, "user-2");
        await using var otherScope = other.CreateScope();
        var foreign = await otherScope.Get<IUploadedFiles>().OpenAsync(file, cancellationToken: Ct);
        foreign.Error.Code.Should().Be(ErrorCodes.UploadNotFound);
    }

    [Theory]
    [InlineData(StoreHost.EntityFrameworkCore)]
    [InlineData(StoreHost.Sql)]
    public async Task Commit_JoinsTheCallersUnitOfWork(StoreHost kind) {
        var shared = await fixture.GetHostAsync(kind);
        var (container, file) = await StageAsync(shared, "user-1");
        await using var host = CreateUploadsHost(shared, container, "user-1");

        await using (var scope = host.CreateScope()) {
            // Disposed without a commit: the unit of work rolls back, and the upload stays pending.
            await using var rolledBack = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await scope.Get<IUploadedFiles>().CommitAsync(file, cancellationToken: Ct)).IsSuccess.Should().BeTrue();
        }

        (await StateAsync(shared, file.Id)).Should().Be((int)BlobLifecycleState.Pending);

        await using (var scope = host.CreateScope()) {
            await using var committed = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            var kept = await scope.Get<IUploadedFiles>().CommitAsync(file, cancellationToken: Ct);
            await committed.CommitAsync(Ct);

            kept.Value.BlobId.Should().Be(file.Id);
        }

        (await StateAsync(shared, file.Id)).Should().Be((int)BlobLifecycleState.Committed);
    }

    // Stages an upload the way the endpoints do: pending, owned, named "{owner}/{guid}/{fileName}", in a container of
    // the test's own so tests stay isolated.
    private static async Task<(string Container, UploadedFile File)> StageAsync(StoreTestHost host, string owner) {
        var container = $"uploads-{Guid.NewGuid():N}";
        await using var scope = host.CreateScope();
        var blobRef = await scope.Get<IBlobStore>().SaveAsync(new BlobUploadRequest {
            Container = container,
            Name = $"{owner}/{Guid.CreateVersion7():N}/statement.csv",
            ContentType = "text/csv",
            InitialState = BlobLifecycleState.Pending,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30),
            OwnerId = owner
        }, new MemoryStream(Csv), Ct);
        return (container, new UploadedFile { Id = blobRef.Value });
    }

    private StoreTestHost CreateUploadsHost(StoreTestHost host, string container, string userId) {
        return fixture.CreatePeer(host, services => {
            services.AddSingleton<ICurrentUser>(new FakeCurrentUser(userId));
            services.AddElarionUploadedFiles(options => options.Containers = [container]);
        });
    }

    private sealed class FakeCurrentUser(string userId) : ICurrentUser {
        public string UserId { get; } = userId;

        public string? Email => null;

        public IReadOnlyList<string> Roles => [];

        public bool IsAuthenticated => true;

        public bool IsInRole(string role) {
            return false;
        }
    }
}
