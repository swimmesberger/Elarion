using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Elarion.Auditing.PostgreSql;

/// <summary>
/// A layout of the bytes a seal is made of. Its name is the first thing a seal signs, so the signature says which layout a
/// seal has, and nobody without the key can pass one off as the other. A layout never changes: a new one is added, and the
/// earlier ones stay for the seals that have them.
/// </summary>
internal enum AuditSealLayout {
    /// <summary>The layout of ADR-0229, which knows no tenant.</summary>
    V1 = 1,

    /// <summary>The layout of ADR-0318: the digest covers the tenant of each record.</summary>
    V2 = 2
}

/// <summary>
/// The bytes a seal is made of (ADR-0229): the digest over a seal's records, and the content of a chain entry that is
/// signed. Both are fixed per <see cref="AuditSealLayout"/>: a change to either makes every earlier seal fail.
/// </summary>
internal static class AuditSealContent {
    /// <summary>The layout of a new seal.</summary>
    public const AuditSealLayout Current = AuditSealLayout.V2;

    /// <summary>The layout's name, the first bytes of every signed content.</summary>
    private static ReadOnlySpan<byte> NameOf(AuditSealLayout layout) {
        return layout == AuditSealLayout.V1 ? "elarion.audit.seal/v1"u8 : "elarion.audit.seal/v2"u8;
    }

    /// <summary>
    /// Orders records by their id as PostgreSQL orders a <c>uuid</c>, byte by byte, so sealing and verification digest
    /// the same sequence whatever order the database answered in.
    /// </summary>
    public static void SortById(List<AuditLogRow> records) {
        records.Sort(static (left, right) => {
            Span<byte> a = stackalloc byte[16];
            Span<byte> b = stackalloc byte[16];
            left.Id.TryWriteBytes(a, true, out _);
            right.Id.TryWriteBytes(b, true, out _);
            return a.SequenceCompareTo(b);
        });
    }

    /// <summary>
    /// SHA-256 over <paramref name="records"/>, in the order given: per record its id, the time it occurred, and each
    /// of its text columns with a marker for <see langword="null"/> and its length, so no two different records, and
    /// no two different sequences of records, share their bytes.
    /// </summary>
    public static byte[] Digest(List<AuditLogRow> records, AuditSealLayout layout) {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new ArrayBufferWriter<byte>(512);
        foreach (var record in records) {
            buffer.ResetWrittenCount();
            record.Id.TryWriteBytes(buffer.GetSpan(16), true, out _);
            buffer.Advance(16);
            Write(buffer, record.OccurredAtUtc);
            Write(buffer, record.Action);
            Write(buffer, record.Module);
            Write(buffer, record.UserId);
            if (layout != AuditSealLayout.V1) Write(buffer, record.TenantId);
            Write(buffer, record.ResourceType);
            Write(buffer, record.ResourceId);
            Write(buffer, record.ParentResourceType);
            Write(buffer, record.ParentResourceId);
            Write(buffer, record.Outcome);
            Write(buffer, record.ErrorKind);
            Write(buffer, record.CorrelationId);
            Write(buffer, record.Changes);
            Write(buffer, record.Details);
            hash.AppendData(buffer.WrittenSpan);
        }

        return hash.GetHashAndReset();
    }

    /// <summary>The content of a chain entry that its signature covers: every column but the signature.</summary>
    public static byte[] Signed(AuditSealRow entry, AuditSealLayout layout) {
        var buffer = new ArrayBufferWriter<byte>(256);
        buffer.Write(NameOf(layout));
        Write(buffer, entry.SealNo);
        Write(buffer, entry.Kind);
        Write(buffer, entry.SealedAtUtc);
        Write(buffer, entry.RecordCount);
        Write(buffer, entry.LastOccurredAtUtc);
        Write(buffer, entry.RecordsDigest);
        Write(buffer, entry.PurgedThrough);
        Write(buffer, entry.KeyId);
        Write(buffer, entry.PreviousSignature);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// A time as PostgreSQL keeps it, to the microsecond: what is signed must equal what is read back.
    /// </summary>
    public static DateTimeOffset AsStored(DateTimeOffset time) {
        var utc = time.ToUniversalTime();
        return new DateTimeOffset(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
    }

    private static void Write(ArrayBufferWriter<byte> buffer, long value) {
        BinaryPrimitives.WriteInt64BigEndian(buffer.GetSpan(8), value);
        buffer.Advance(8);
    }

    private static void Write(ArrayBufferWriter<byte> buffer, long? value) {
        WriteMarker(buffer, value is not null);
        if (value is { } number) Write(buffer, number);
    }

    private static void Write(ArrayBufferWriter<byte> buffer, DateTimeOffset value) {
        Write(buffer, value.UtcTicks);
    }

    private static void Write(ArrayBufferWriter<byte> buffer, DateTimeOffset? value) {
        WriteMarker(buffer, value is not null);
        if (value is { } time) Write(buffer, time);
    }

    private static void Write(ArrayBufferWriter<byte> buffer, string? value) {
        WriteMarker(buffer, value is not null);
        if (value is null) return;

        var length = Encoding.UTF8.GetByteCount(value);
        BinaryPrimitives.WriteInt32BigEndian(buffer.GetSpan(4), length);
        buffer.Advance(4);
        Encoding.UTF8.GetBytes(value, buffer.GetSpan(length));
        buffer.Advance(length);
    }

    private static void Write(ArrayBufferWriter<byte> buffer, byte[]? value) {
        WriteMarker(buffer, value is not null);
        if (value is null) return;

        BinaryPrimitives.WriteInt32BigEndian(buffer.GetSpan(4), value.Length);
        buffer.Advance(4);
        buffer.Write(value);
    }

    private static void WriteMarker(ArrayBufferWriter<byte> buffer, bool present) {
        buffer.GetSpan(1)[0] = present ? (byte)1 : (byte)0;
        buffer.Advance(1);
    }
}
