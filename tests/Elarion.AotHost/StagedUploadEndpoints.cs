using Elarion.Abstractions.Identity;
using Elarion.Blobs;
using Elarion.Blobs.AspNetCore;

namespace Elarion.AotHost;

/// <summary>
/// A staged upload over plain routes, as a host with an upload protocol of its own maps one: create, append parts at an
/// offset, complete with the SHA-256 of the whole. The completed blob is a pending one of the caller, so the package's own
/// download endpoint serves it.
/// </summary>
internal static class StagedUploadEndpoints {
    public static void Map(IEndpointRouteBuilder endpoints) {
        var group = endpoints.MapGroup("/staged").RequireAuthorization();

        group.MapPost("", static async (HttpContext context, IStagedUploadStore uploads, ICurrentUser user,
            TimeProvider clock) => {
            var upload = await uploads.CreateAsync(new StagedUploadCreation {
                Length = null,
                ContentType = "application/octet-stream",
                OwnerId = user.UserId,
                ExpiresAt = clock.GetUtcNow().AddMinutes(10),
            }, context.RequestAborted);
            return Results.Text(upload.Id);
        });

        group.MapPatch("/{id}", static async (HttpContext context, string id, long offset, IStagedUploadStore uploads,
            ICurrentUser user) => {
            if (await OwnedAsync(uploads, id, user, context.RequestAborted) is null) return Results.NotFound();
            var upload = await uploads.AppendAsync(id, offset, context.Request.Body, context.RequestAborted);
            return Results.Text(upload.Offset.ToString());
        });

        group.MapPut("/{id}", static async (HttpContext context, string id, string sha256, IStagedUploadStore uploads,
            BlobUploadEndpointOptions options, ICurrentUser user, TimeProvider clock) => {
            if (await OwnedAsync(uploads, id, user, context.RequestAborted) is null) return Results.NotFound();
            try {
                var expiresAt = clock.GetUtcNow().AddMinutes(10);
                var upload = await uploads.CompleteAsync(id, new StagedUploadCompletion {
                    SessionExpiresAt = expiresAt,
                    BlobExpiresAt = expiresAt,
                    Container = options.Container,
                    Name = $"{user.UserId}/{id}/package.bin",
                    ExpectedContentSha256 = sha256,
                }, context.RequestAborted);
                return Results.Text(upload.BlobRef!.Value.Value);
            }
            catch (BlobDigestMismatchException mismatch) {
                return Results.Text(mismatch.Actual, statusCode: StatusCodes.Status400BadRequest);
            }
        });
    }

    private static async Task<StagedUpload?> OwnedAsync(IStagedUploadStore uploads, string id, ICurrentUser user,
        CancellationToken cancellationToken) {
        var upload = await uploads.GetAsync(id, cancellationToken);
        return upload?.OwnerId == user.UserId ? upload : null;
    }
}
