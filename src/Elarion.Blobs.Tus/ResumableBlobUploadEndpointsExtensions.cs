using System.Globalization;
using System.Text;
using Elarion;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Identity;
using Elarion.Blobs;
using Elarion.Blobs.Tus;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>
/// Maps the tus 1.0 resumable-upload endpoints (Core + Creation + Expiration + Termination) — a pure
/// protocol adapter over the <see cref="IStagedUploadStore"/> seam. A completed upload produces a pending
/// blob whose reference is returned in the <c>Elarion-Blob-Ref</c> response header (also available on
/// <c>HEAD</c>); the client passes that reference when creating the owning entity, and an uncommitted
/// upload is reclaimed by garbage collection.
/// </summary>
public static class ResumableBlobUploadEndpointsExtensions {
    /// <summary>
    /// Maps the tus endpoints under the configured route prefix and returns the route group so the host can
    /// apply conventions (most importantly <c>.RequireAuthorization(...)</c>).
    /// </summary>
    /// <remarks>
    /// A creation may name an <see cref="UploadPolicy"/> with the <c>policy</c> key of <c>Upload-Metadata</c> (and the
    /// record it is for with <c>resourceId</c>): its <see cref="UploadPolicy.MaxBytes"/> replaces <c>MaxSize</c>, its
    /// content types are checked against the declared <c>filetype</c>, and its check runs before the session exists. A
    /// <c>PATCH</c> may carry all the bytes the upload still lacks: the request's body-size limit is raised to that when
    /// the server's is lower.
    /// </remarks>
    public static RouteGroupBuilder MapElarionResumableBlobUploads(this IEndpointRouteBuilder endpoints) {
        ArgumentNullException.ThrowIfNull(endpoints);

        var options = endpoints.ServiceProvider.GetRequiredService<ResumableBlobUploadOptions>();
        var group = endpoints.MapGroup(options.RoutePrefix);

        // AOT-safe RequestDelegate overloads: typed method groups here would route through the
        // reflection-based RequestDelegateFactory, which is broken under Native AOT for framework-owned
        // call sites (ADR-0071). The shape MethodInfos keep ApiExplorer describing the endpoints exactly
        // as the typed signatures did; HEAD and PATCH share one shape because their signatures match.
        var optionsShape = ((Func<HttpContext, ResumableBlobUploadOptions, Task>)OptionsApiShape).Method;
        var sessionShape =
            ((Func<HttpContext, string, ICurrentUser, IStagedUploadStore, ResumableBlobUploadOptions,
                TimeProvider, CancellationToken, Task>)SessionApiShape).Method;

        group.MapMethods("", ["OPTIONS"], (RequestDelegate)OptionsAsync).WithMetadata(optionsShape);
        group.MapMethods("/{id}", ["OPTIONS"], (RequestDelegate)OptionsAsync).WithMetadata(optionsShape);
        group.MapPost("", (RequestDelegate)CreateAsync)
            .WithMetadata(
                ((Func<HttpContext, ICurrentUser, IStagedUploadStore, ResumableBlobUploadOptions,
                    TimeProvider, CancellationToken, Task>)CreateApiShape).Method);
        group.MapMethods("/{id}", ["HEAD"], (RequestDelegate)HeadAsync).WithMetadata(sessionShape);
        group.MapMethods("/{id}", ["PATCH"], (RequestDelegate)PatchAsync).WithMetadata(sessionShape);
        group.MapDelete("/{id}", (RequestDelegate)DeleteAsync)
            .WithMetadata(
                ((Func<HttpContext, string, ICurrentUser, IStagedUploadStore, CancellationToken, Task>)
                    DeleteApiShape).Method);

        return group;
    }

    private static Task OptionsAsync(HttpContext context) {
        return OptionsCoreAsync(context, context.RequestServices.GetRequiredService<ResumableBlobUploadOptions>());
    }

    private static Task CreateAsync(HttpContext context) {
        var services = context.RequestServices;
        return CreateCoreAsync(
            context,
            services.GetRequiredService<ICurrentUser>(),
            services.GetRequiredService<IStagedUploadStore>(),
            services.GetRequiredService<ResumableBlobUploadOptions>(),
            services.GetRequiredService<TimeProvider>(),
            context.RequestAborted);
    }

    private static Task HeadAsync(HttpContext context) {
        var services = context.RequestServices;
        return HeadCoreAsync(
            context,
            RouteId(context),
            services.GetRequiredService<ICurrentUser>(),
            services.GetRequiredService<IStagedUploadStore>(),
            services.GetRequiredService<ResumableBlobUploadOptions>(),
            services.GetRequiredService<TimeProvider>(),
            context.RequestAborted);
    }

    private static Task PatchAsync(HttpContext context) {
        var services = context.RequestServices;
        return PatchCoreAsync(
            context,
            RouteId(context),
            services.GetRequiredService<ICurrentUser>(),
            services.GetRequiredService<IStagedUploadStore>(),
            services.GetRequiredService<ResumableBlobUploadOptions>(),
            services.GetRequiredService<TimeProvider>(),
            context.RequestAborted);
    }

    private static Task DeleteAsync(HttpContext context) {
        var services = context.RequestServices;
        return DeleteCoreAsync(
            context,
            RouteId(context),
            services.GetRequiredService<ICurrentUser>(),
            services.GetRequiredService<IStagedUploadStore>(),
            context.RequestAborted);
    }

    // The {id} token is always present when the matched template contains it.
    private static string RouteId(HttpContext context) {
        return context.Request.RouteValues["id"]!.ToString()!;
    }

    /// <summary>
    /// OpenAPI shape for the tus OPTIONS endpoints — never invoked; ApiExplorer reads parameters from
    /// this signature.
    /// </summary>
    private static Task OptionsApiShape(HttpContext context, ResumableBlobUploadOptions options) {
        throw new NotSupportedException("OpenAPI metadata shape only; requests execute through the RequestDelegate.");
    }

    /// <summary>
    /// OpenAPI shape for the tus creation endpoint — never invoked; ApiExplorer reads parameters from
    /// this signature.
    /// </summary>
    private static Task CreateApiShape(
        HttpContext context,
        ICurrentUser currentUser,
        IStagedUploadStore store,
        ResumableBlobUploadOptions options,
        TimeProvider timeProvider,
        CancellationToken cancellationToken) {
        throw new NotSupportedException("OpenAPI metadata shape only; requests execute through the RequestDelegate.");
    }

    /// <summary>
    /// OpenAPI shape for the tus HEAD/PATCH session endpoints — never invoked; ApiExplorer reads
    /// parameters from this signature.
    /// </summary>
    private static Task SessionApiShape(
        HttpContext context,
        string id,
        ICurrentUser currentUser,
        IStagedUploadStore store,
        ResumableBlobUploadOptions options,
        TimeProvider timeProvider,
        CancellationToken cancellationToken) {
        throw new NotSupportedException("OpenAPI metadata shape only; requests execute through the RequestDelegate.");
    }

    /// <summary>
    /// OpenAPI shape for the tus termination endpoint — never invoked; ApiExplorer reads parameters from
    /// this signature.
    /// </summary>
    private static Task DeleteApiShape(
        HttpContext context,
        string id,
        ICurrentUser currentUser,
        IStagedUploadStore store,
        CancellationToken cancellationToken) {
        throw new NotSupportedException("OpenAPI metadata shape only; requests execute through the RequestDelegate.");
    }

    private static Task OptionsCoreAsync(HttpContext context, ResumableBlobUploadOptions options) {
        var response = context.Response;
        response.Headers[TusProtocol.Resumable] = TusProtocol.Version;
        response.Headers[TusProtocol.VersionHeader] = TusProtocol.Version;
        response.Headers[TusProtocol.Extension] = TusProtocol.Extensions;
        if (options.MaxSize is long max)
            response.Headers[TusProtocol.MaxSize] = max.ToString(CultureInfo.InvariantCulture);

        response.StatusCode = StatusCodes.Status204NoContent;
        return Task.CompletedTask;
    }

    private static async Task CreateCoreAsync(
        HttpContext context,
        ICurrentUser currentUser,
        IStagedUploadStore store,
        ResumableBlobUploadOptions options,
        TimeProvider timeProvider,
        CancellationToken cancellationToken) {
        var response = context.Response;
        SetResumable(response);

        if (!currentUser.IsAuthenticated) {
            response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!TryGetLong(context.Request.Headers[TusProtocol.UploadLength], out var length) || length < 0) {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var rawMetadata = context.Request.Headers[TusProtocol.UploadMetadata].ToString();
        var metadata = TusMetadata.Parse(rawMetadata);
        var fileName = SanitizeFileName(Pick(metadata, "filename", "name"));
        var contentType = Pick(metadata, "filetype", "type") is { Length: > 0 } type
            ? type
            : "application/octet-stream";

        var maxSize = options.MaxSize;
        if (metadata.TryGetValue("policy", out var policyName) && policyName.Length > 0) {
            var policies = context.RequestServices.GetService<UploadPolicies>();
            if (policies is null || !policies.TryGet(policyName, out var policy)) {
                response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            // Before the session exists, so a refused upload sends no bytes. Not found, so the record it names is not
            // confirmed to exist.
            var allowed = await policy.AllowsAsync(
                new UploadPolicyContext {
                    Policy = policyName,
                    ResourceId = metadata.TryGetValue("resourceId", out var resourceId) && resourceId.Length > 0
                        ? resourceId
                        : null,
                    User = currentUser,
                    Services = context.RequestServices,
                    Length = length
                },
                cancellationToken);
            if (!allowed) {
                response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            if (policy.ContentTypes is { Count: > 0 } accepted && !IsAccepted(contentType, accepted)) {
                response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            maxSize = policy.MaxBytes ?? maxSize;
        }

        if (maxSize is long max && length > max) {
            response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        var upload = await store.CreateAsync(
            new StagedUploadCreation {
                Container = options.Container,
                Name = $"{currentUser.UserId}/{Guid.CreateVersion7():N}/{fileName}",
                Length = length,
                ContentType = contentType,
                Metadata = string.IsNullOrEmpty(rawMetadata) ? null : rawMetadata,
                OwnerId = currentUser.UserId,
                ExpiresAt = timeProvider.GetUtcNow() + options.UploadExpiry
            },
            cancellationToken);

        // A zero-length upload is complete on creation (tus needs no PATCH), so seal it now — completion
        // yields the blob reference the same way a final PATCH would.
        if (length == 0) upload = await CompleteAsync(store, upload.Id, options, timeProvider, cancellationToken);

        response.Headers.Location = BuildLocation(context, options.RoutePrefix, upload.Id);
        response.Headers[TusProtocol.UploadOffset] = upload.Offset.ToString(CultureInfo.InvariantCulture);
        SetExpires(response, upload);
        SetBlobRef(response, upload);
        response.StatusCode = StatusCodes.Status201Created;
    }

    private static async Task HeadCoreAsync(
        HttpContext context,
        string id,
        ICurrentUser currentUser,
        IStagedUploadStore store,
        ResumableBlobUploadOptions options,
        TimeProvider timeProvider,
        CancellationToken cancellationToken) {
        var response = context.Response;
        SetResumable(response);

        var upload = await store.GetAsync(id, cancellationToken);
        if (upload is null || !IsOwner(upload, currentUser)) {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // Self-heal the crash window between the last append and completion: a session that has all its
        // bytes but no blob reference is completed (idempotently) right here, so the client's status probe
        // yields the reference instead of a forever-stuck "done but ref-less" upload.
        if (upload is { Length: long total, IsComplete: false } && upload.Offset >= total)
            try {
                upload = await CompleteAsync(store, id, options, timeProvider, cancellationToken);
            }
            catch (StagedUploadConflictException) {
                // Raced by a concurrent completion or delete; serve the current state.
                upload = await store.GetAsync(id, cancellationToken);
                if (upload is null || !IsOwner(upload, currentUser)) {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
            }

        response.Headers.CacheControl = "no-store";
        response.Headers[TusProtocol.UploadOffset] = upload.Offset.ToString(CultureInfo.InvariantCulture);
        if (upload.Length is long length)
            response.Headers[TusProtocol.UploadLength] = length.ToString(CultureInfo.InvariantCulture);

        if (upload.Metadata is not null) response.Headers[TusProtocol.UploadMetadata] = upload.Metadata;

        SetExpires(response, upload);
        SetBlobRef(response, upload);
        response.StatusCode = StatusCodes.Status200OK;
    }

    private static async Task PatchCoreAsync(
        HttpContext context,
        string id,
        ICurrentUser currentUser,
        IStagedUploadStore store,
        ResumableBlobUploadOptions options,
        TimeProvider timeProvider,
        CancellationToken cancellationToken) {
        var response = context.Response;
        SetResumable(response);

        if (!currentUser.IsAuthenticated) {
            response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!IsOffsetContentType(context.Request.ContentType)) {
            response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }

        var upload = await store.GetAsync(id, cancellationToken);
        if (upload is null || !IsOwner(upload, currentUser)) {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (upload.ExpiresAt <= timeProvider.GetUtcNow()) {
            response.StatusCode = StatusCodes.Status410Gone;
            return;
        }

        if (!TryGetLong(context.Request.Headers[TusProtocol.UploadOffset], out var offset)) {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (offset != upload.Offset) {
            response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        // A chunk may carry the bytes the upload still lacks: the request's body limit is raised to that when the
        // server's is lower, so an upload whose length a policy allows arrives in one PATCH without raising the server's
        // limit for every route. Never lowered: the store reads no more than the upload lacks anyway.
        if (upload.Length is long declaredLength
            && context.Features.Get<IHttpMaxRequestBodySizeFeature>() is
                { IsReadOnly: false, MaxRequestBodySize: { } current } bodyLimit
            && current < declaredLength - upload.Offset)
            bodyLimit.MaxRequestBodySize = declaredLength - upload.Offset;

        StagedUpload updated;
        try {
            updated = await store.AppendAsync(id, offset, context.Request.Body, cancellationToken);

            // tus 1.0 declares the length up front, so the append that reaches it completes the upload —
            // the explicit-completion analog of the IETF draft's Upload-Complete flag.
            if (updated is { Length: long total, IsComplete: false } && updated.Offset >= total)
                updated = await CompleteAsync(store, id, options, timeProvider, cancellationToken);
        }
        catch (StagedUploadConflictException) {
            response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge) {
            // More bytes than the server accepts in one request; the store keeps only the committed offset.
            response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        response.Headers[TusProtocol.UploadOffset] = updated.Offset.ToString(CultureInfo.InvariantCulture);
        SetExpires(response, updated);
        SetBlobRef(response, updated);
        response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static async Task DeleteCoreAsync(
        HttpContext context,
        string id,
        ICurrentUser currentUser,
        IStagedUploadStore store,
        CancellationToken cancellationToken) {
        var response = context.Response;
        SetResumable(response);

        var upload = await store.GetAsync(id, cancellationToken);
        if (upload is null || !IsOwner(upload, currentUser)) {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await store.DeleteAsync(id, cancellationToken);
        response.StatusCode = StatusCodes.Status204NoContent;
    }

    // Completion policy is the endpoint's: the pending blob's time-to-live and the completed session's
    // retention window are computed here and handed to the store as data.
    private static Task<StagedUpload> CompleteAsync(
        IStagedUploadStore store,
        string id,
        ResumableBlobUploadOptions options,
        TimeProvider timeProvider,
        CancellationToken cancellationToken) {
        var now = timeProvider.GetUtcNow();
        return store.CompleteAsync(
            id,
            new StagedUploadCompletion {
                SessionExpiresAt = now + options.CompletedSessionRetention,
                BlobExpiresAt = now + options.Ttl
            },
            cancellationToken);
    }

    private static void SetResumable(HttpResponse response) {
        response.Headers[TusProtocol.Resumable] = TusProtocol.Version;
    }

    private static void SetExpires(HttpResponse response, StagedUpload upload) {
        response.Headers[TusProtocol.UploadExpires] = upload.ExpiresAt.ToString("R", CultureInfo.InvariantCulture);
    }

    private static void SetBlobRef(HttpResponse response, StagedUpload upload) {
        if (upload.BlobRef is { } blobRef) response.Headers[TusProtocol.BlobRef] = blobRef.Value;
    }

    // Owner-scoped operations require an authenticated caller whose id matches the upload's recorded owner.
    // A session with no recorded owner is denied to everyone (fail closed), matching the direct-upload
    // endpoint's stance, so a null/empty owner id can never be matched by an unauthenticated caller.
    private static bool IsOwner(StagedUpload upload, ICurrentUser currentUser) {
        return currentUser.IsAuthenticated
               && upload.OwnerId is not null
               && string.Equals(upload.OwnerId, currentUser.UserId, StringComparison.Ordinal);
    }

    // Case-insensitive, parameters such as "; charset" ignored, as the direct endpoint compares them.
    private static bool IsAccepted(string contentType, IReadOnlyCollection<string> accepted) {
        var actual = MediaType(contentType);
        foreach (var candidate in accepted)
            if (string.Equals(MediaType(candidate), actual, StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    private static string MediaType(string contentType) {
        var semicolon = contentType.IndexOf(';');
        return (semicolon >= 0 ? contentType[..semicolon] : contentType).Trim();
    }

    private static bool IsOffsetContentType(string? contentType) {
        return contentType is not null
               && contentType.StartsWith(TusProtocol.OffsetContentType, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetLong(string? value, out long result) {
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
    }

    private static string? Pick(IReadOnlyDictionary<string, string> metadata, string primary, string fallback) {
        if (metadata.TryGetValue(primary, out var value) && value.Length > 0) return value;

        return metadata.TryGetValue(fallback, out var alternate) && alternate.Length > 0 ? alternate : null;
    }

    private static string SanitizeFileName(string? name) {
        if (string.IsNullOrWhiteSpace(name)) return "upload";

        var leaf = name.Replace('\\', '/');
        var slash = leaf.LastIndexOf('/');
        if (slash >= 0) leaf = leaf[(slash + 1)..];

        // Strip control characters and double quotes: a CR/LF or quote in the stored name would later be
        // rejected by the server when rendered into the download Content-Disposition header, leaving the
        // blob permanently undownloadable. (Mirrored in the direct upload transport's sanitizer.)
        var builder = new StringBuilder(leaf.Length);
        foreach (var ch in leaf)
            if (!char.IsControl(ch) && ch != '"')
                builder.Append(ch);

        leaf = builder.ToString();
        return string.IsNullOrWhiteSpace(leaf) ? "upload" : leaf;
    }

    // The public base URL when the host knows one (ADR-0205), so the URL is right behind a proxy whose forwarded headers
    // the host does not apply; else the request's own, as the caller that chose its Host reads the answer.
    private static string BuildLocation(HttpContext context, string routePrefix, string id) {
        var path = $"{routePrefix}/{id}";
        if (context.RequestServices.GetService<IPublicBaseUrl>()?.Find() is { } baseUrl)
            return PublicBaseUrl.Combine(baseUrl, path).AbsoluteUri;

        var request = context.Request;
        return $"{request.Scheme}://{request.Host}{request.PathBase}{path}";
    }
}
