using System.Text;

namespace Elarion.Migrations;

/// <summary>
/// Where a database stands in the migration plan (ADR-0160): for each stream, the highest version applied. A store per
/// tenant records it per tenant in the catalog after the plan ran on the tenant's store, and refuses a tenant whose
/// recorded position does not cover the one this node's plan requires, so that no tenant is served on an older schema.
/// Repeatable steps do not count. Versions compare within their stream only, as the plan compares them.
/// </summary>
public sealed class MigrationPosition : IEquatable<MigrationPosition> {
    private const string ApplicationKey = "";
    private readonly SortedDictionary<string, MigrationVersion> _streams;

    private MigrationPosition(SortedDictionary<string, MigrationVersion> streams) {
        _streams = streams;
    }

    /// <summary>The position of a database no versioned step ran on.</summary>
    public static MigrationPosition Empty { get; } = new(new SortedDictionary<string, MigrationVersion>(StringComparer.Ordinal));

    /// <summary>The highest version per stream; the key of the application's stream is the empty string.</summary>
    public IReadOnlyDictionary<string, string> Streams =>
        _streams.ToDictionary(pair => pair.Key, pair => pair.Value.Text, StringComparer.Ordinal);

    /// <summary>
    /// The position a database has once every versioned step and baseline script of <paramref name="plan"/> ran:
    /// what a node whose plan this is requires.
    /// </summary>
    /// <param name="plan">The plan, as <see cref="IMigrationRunner.DescribePlan"/> describes it.</param>
    public static MigrationPosition Of(IReadOnlyList<MigrationStreamInfo> plan) {
        ArgumentNullException.ThrowIfNull(plan);
        var streams = new SortedDictionary<string, MigrationVersion>(StringComparer.Ordinal);
        foreach (var stream in plan)
        foreach (var step in stream.Steps) {
            if (step.Version is null || !MigrationVersion.TryParse(step.Version, out var version)) continue;

            var key = stream.Name ?? ApplicationKey;
            if (!streams.TryGetValue(key, out var highest) || version.CompareTo(highest) > 0)
                streams[key] = version;
        }

        return new MigrationPosition(streams);
    }

    /// <summary>
    /// Whether a database at this position may be served by a node that requires <paramref name="required"/>: every
    /// stream the requirement names is here, at the required version or above. A stream only this position names (a
    /// newer node's) does not matter.
    /// </summary>
    public bool Covers(MigrationPosition required) {
        ArgumentNullException.ThrowIfNull(required);
        foreach (var (stream, version) in required._streams)
            if (!_streams.TryGetValue(stream, out var mine) || mine.CompareTo(version) < 0)
                return false;

        return true;
    }

    /// <summary>
    /// The higher of the two versions per stream: what a database is at after a node ran its plan on it, which never
    /// lowers what a newer node recorded before.
    /// </summary>
    public MigrationPosition Merge(MigrationPosition other) {
        ArgumentNullException.ThrowIfNull(other);
        var streams = new SortedDictionary<string, MigrationVersion>(_streams, StringComparer.Ordinal);
        foreach (var (stream, version) in other._streams)
            if (!streams.TryGetValue(stream, out var mine) || mine.CompareTo(version) < 0)
                streams[stream] = version;

        return new MigrationPosition(streams);
    }

    /// <summary>
    /// Reads the text <see cref="ToString"/> writes: one line per stream, <c>stream=version</c>, the application's stream
    /// with an empty name. <see langword="null"/> or empty text is <see cref="Empty"/>.
    /// </summary>
    /// <exception cref="FormatException">A line is not <c>stream=version</c> with a valid version.</exception>
    public static MigrationPosition Parse(string? text) {
        if (string.IsNullOrWhiteSpace(text)) return Empty;

        var streams = new SortedDictionary<string, MigrationVersion>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            var separator = line.LastIndexOf('=');
            if (separator < 0 || !MigrationVersion.TryParse(line[(separator + 1)..], out var version))
                throw new FormatException($"'{line}' is not a stream and a version (stream=version).");

            streams[line[..separator]] = version;
        }

        return new MigrationPosition(streams);
    }

    /// <summary>The text form: one line per stream, <c>stream=version</c>, ordered by stream name.</summary>
    public override string ToString() {
        var text = new StringBuilder();
        foreach (var (stream, version) in _streams) {
            if (text.Length > 0) text.Append('\n');
            text.Append(stream).Append('=').Append(version.Text);
        }

        return text.ToString();
    }

    /// <inheritdoc />
    public bool Equals(MigrationPosition? other) {
        return other is not null && Covers(other) && other.Covers(this) && other._streams.Count == _streams.Count;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) {
        return Equals(obj as MigrationPosition);
    }

    /// <inheritdoc />
    public override int GetHashCode() {
        return _streams.Count;
    }
}
