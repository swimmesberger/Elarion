using Elarion.Abstractions.Coordination;
using Elarion.Sql;

namespace Elarion.DataProtection.PostgreSql;

/// <summary>One encrypted copy of an entry, a row of <c>elarion_key_ring</c>.</summary>
internal sealed record KeyRingRow {
    public required string Name { get; init; }

    public required string MasterKeyId { get; init; }

    public required string ApplicationName { get; init; }

    public required byte[] Payload { get; init; }

    public required DateTimeOffset StoredAt { get; init; }
}

/// <summary>The statements on <c>elarion_key_ring</c>. No statement updates a row.</summary>
internal static partial class KeyRingStatements {
    /// <summary>What the lock hashes: one writer at a time in a database.</summary>
    public static readonly string LockText = AdvisoryLockKey.FrameworkText(AdvisoryLockKey.Scopes.KeyRing, "ring");

    [SqlQuery("SELECT pg_advisory_xact_lock(hashtextextended(@text, 0))")]
    public static partial SqlQuery Lock(string text);

    [SqlQuery("""
        SELECT name, master_key_id, application_name, payload, stored_at FROM elarion_key_ring
        ORDER BY stored_at, name, master_key_id
        """)]
    public static partial SqlQuery<List<KeyRingRow>> All();

    [SqlQuery("SELECT count(*) FROM elarion_key_ring")]
    public static partial SqlQuery<long> Count();

    [SqlQuery("""
        INSERT INTO elarion_key_ring (name, master_key_id, application_name, payload, stored_at)
        VALUES (@name, @masterKeyId, @applicationName, @payload, now())
        ON CONFLICT (name, master_key_id) DO NOTHING
        """)]
    public static partial SqlQuery<int> Insert(string name, string masterKeyId, string applicationName, byte[] payload);

    [SqlQuery("DELETE FROM elarion_key_ring WHERE master_key_id <> @masterKeyId")]
    public static partial SqlQuery<int> DeleteOthers(string masterKeyId);
}
