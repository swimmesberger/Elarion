using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Elarion.Journals;

/// <summary>
/// What is made from the hash of a key. It is computed here and stored with the entry, so it does not depend on the version
/// of a database server; changing <see cref="BucketOf"/> would tear the order of the keys in the entries that are there.
/// </summary>
internal static class JournalHash {
    /// <summary>The parts a journal's keys fall into.</summary>
    public const int Buckets = 64;

    /// <summary>The slices the nodes share the work of a consumer in.</summary>
    public const int Slices = 16;

    public const int BucketsPerSlice = Buckets / Slices;

    /// <summary>A key as it is told apart from those of the other tenants.</summary>
    public static string InTenant(string? tenant, string key) {
        return tenant is null ? key : $"{tenant}/{key}";
    }

    /// <summary>The bucket of an entry: its key's, or its own without one.</summary>
    public static short BucketOf(string? tenant, string? key, Guid id) {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        if (key is null) {
            Span<byte> bytes = stackalloc byte[16];
            id.TryWriteBytes(bytes, true, out _);
            SHA256.HashData(bytes, hash);
        }
        else Hash(InTenant(tenant, key), hash);

        return (short)(hash[0] % Buckets);
    }

    public static int SliceOf(short bucket) {
        return bucket / BucketsPerSlice;
    }

    /// <summary>
    /// The id under which <paramref name="consumer"/> handles the entry: the entry's time, and the rest from both, so two
    /// consumers never send the same one to another system.
    /// </summary>
    public static Guid MessageId(string consumer, Guid entry) {
        Span<byte> id = stackalloc byte[16];
        entry.TryWriteBytes(id, true, out _);
        var name = Encoding.UTF8.GetBytes(consumer);
        var both = new byte[id.Length + name.Length];
        id.CopyTo(both);
        name.CopyTo(both, id.Length);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(both, hash);
        hash[..10].CopyTo(id[6..]);
        id[6] = (byte)(id[6] & 0x0F | 0x70); // Version 7,
        id[8] = (byte)(id[8] & 0x3F | 0x80); // and the variant every such id has.
        return new Guid(id, true);
    }

    /// <summary>Which of <paramref name="workers"/> live workers has the slice; each node computes the same.</summary>
    public static int OwnerOf(string consumer, int slice, int workers) {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        Hash(consumer, hash);
        return (int)((BinaryPrimitives.ReadUInt32BigEndian(hash) + (long)slice) % workers);
    }

    private static void Hash(string text, Span<byte> hash) {
        SHA256.HashData(Encoding.UTF8.GetBytes(text), hash);
    }
}
