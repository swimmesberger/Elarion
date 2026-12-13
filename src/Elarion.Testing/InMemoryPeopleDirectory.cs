using Elarion.Abstractions.Identity;

namespace Elarion.Testing;

/// <summary>
/// An <see cref="IPeopleDirectory"/> that holds the people, groups and memberships a test gives it (ADR-0204), for a
/// module's reference host and its install test, where the host's own accounts are not there.
/// </summary>
/// <remarks>
/// It answers as the contract says: an id it was not given is absent, a person in no group maps to an empty list, and
/// ids compare ordinally. It knows no tenants: register one per test host. Safe to fill and read from several threads.
/// </remarks>
/// <example>
/// <code>
/// var people = new InMemoryPeopleDirectory()
///     .AddGroup("finance", "Finance")
///     .AddPerson("jane", "Jane Doe", "finance");
/// builder.Services.AddSingleton&lt;IPeopleDirectory&gt;(people);
/// </code>
/// </example>
public sealed class InMemoryPeopleDirectory : IPeopleDirectory {
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DirectoryPerson> _people = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DirectoryGroup> _groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _memberships = new(StringComparer.Ordinal);

    /// <summary>Adds or replaces a person, in the groups given (which need not be added as groups).</summary>
    /// <param name="id">The person's id, as <see cref="ICurrentUser.UserId"/> spells it.</param>
    /// <param name="name">The person's display name.</param>
    /// <param name="groupIds">The ids of the groups the person is in.</param>
    /// <returns>This directory.</returns>
    public InMemoryPeopleDirectory AddPerson(string id, string name, params string[] groupIds) {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(groupIds);
        lock (_lock) {
            _people[id] = new DirectoryPerson { Id = id, Name = name };
            _memberships[id] = groupIds.Distinct(StringComparer.Ordinal).ToList();
        }

        return this;
    }

    /// <summary>Adds or replaces a group.</summary>
    /// <param name="id">The group's id.</param>
    /// <param name="name">The group's display name.</param>
    /// <returns>This directory.</returns>
    public InMemoryPeopleDirectory AddGroup(string id, string name) {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(name);
        lock (_lock)
            _groups[id] = new DirectoryGroup { Id = id, Name = name };

        return this;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyDictionary<string, DirectoryPerson>> FindPeopleAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(ids);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock)
            return ValueTask.FromResult(Pick(_people, ids));
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyDictionary<string, DirectoryGroup>> FindGroupsAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(ids);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock)
            return ValueTask.FromResult(Pick(_groups, ids));
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyDictionary<string, IReadOnlyList<string>>> GroupsOfAsync(
        IReadOnlyCollection<string> personIds,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(personIds);
        cancellationToken.ThrowIfCancellationRequested();
        var answer = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        lock (_lock)
            foreach (var id in personIds)
                if (id is not null && _memberships.TryGetValue(id, out var groups))
                    answer[id] = groups.ToArray();

        return ValueTask.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>(answer);
    }

    private static IReadOnlyDictionary<string, T> Pick<T>(Dictionary<string, T> all, IReadOnlyCollection<string> ids) {
        var answer = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var id in ids)
            if (id is not null && all.TryGetValue(id, out var entry))
                answer[id] = entry;

        return answer;
    }
}
