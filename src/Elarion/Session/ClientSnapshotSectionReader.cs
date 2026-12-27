namespace Elarion.Session;

/// <summary>
/// Reads one section for the snapshot of the current scope: what <see cref="SessionHandler"/> asks, whatever the type of
/// the payload. <c>AddElarionClientSnapshotContributor</c> registers one per contributor.
/// </summary>
/// <param name="name">The section's wire name.</param>
/// <param name="read">Answers the payload, or <see langword="null"/> to omit the section.</param>
public sealed class ClientSnapshotSectionReader(string name, Func<CancellationToken, ValueTask<object?>> read) {
    /// <summary>The section's wire name.</summary>
    public string Name { get; } = name;

    /// <summary>Answers the payload, or <see langword="null"/> to omit the section.</summary>
    public ValueTask<object?> ReadAsync(CancellationToken ct) {
        return read(ct);
    }
}
