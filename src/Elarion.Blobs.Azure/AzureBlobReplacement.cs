using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace Elarion.Blobs.Azure;

/// <summary>What a copy inside the service may replace.</summary>
internal static class AzureBlobReplacement {
    /// <summary>
    /// The conditions under which a blob in <paramref name="state"/> may take the place of <paramref name="target"/>. A
    /// committed one replaces anything. A pending one replaces only what is there now, and nothing when that is
    /// committed: application data refers to it, and an expiry would make it collectable.
    /// </summary>
    /// <exception cref="InvalidOperationException">A pending blob would replace a committed one.</exception>
    public static async Task<BlobRequestConditions?> ConditionsAsync(
        BlobClient target,
        BlobLifecycleState state,
        CancellationToken cancellationToken) {
        if (state != BlobLifecycleState.Pending) return null;

        BlobProperties properties;
        try {
            properties = await target.GetPropertiesAsync(cancellationToken: cancellationToken);
        }
        catch (RequestFailedException ex) when (ex.Status == 404) {
            return new BlobRequestConditions { IfNoneMatch = ETag.All };
        }

        ThrowIfCommitted(target, properties);
        return new BlobRequestConditions { IfMatch = properties.ETag };
    }

    /// <summary>Refuses to put a pending blob where <paramref name="properties"/> describe a committed one.</summary>
    public static void ThrowIfCommitted(BlobClient target, BlobProperties properties) {
        if (!AzureBlobMetadata.IsPending(properties.Metadata))
            throw new InvalidOperationException(
                $"Blob {target.BlobContainerName}/{target.Name} is committed; replacing it with a pending one would " +
                "make it eligible for garbage collection.");
    }
}
