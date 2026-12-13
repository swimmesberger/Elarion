namespace Elarion.Abstractions.Identity;

/// <summary>
/// Single-id lookups over <see cref="IPeopleDirectory"/>'s batch members, for a module that shows one person or group.
/// Inside a loop, ask the batch member once instead.
/// </summary>
public static class PeopleDirectoryExtensions {
    /// <summary>The person with <paramref name="id"/>, or <see langword="null"/> when the directory does not know it.</summary>
    /// <param name="directory">The people directory.</param>
    /// <param name="id">The person's id, as <see cref="ICurrentUser.UserId"/> spells it.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    public static async ValueTask<DirectoryPerson?> FindPersonAsync(
        this IPeopleDirectory directory,
        string id,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(id);
        var people = await directory.FindPeopleAsync([id], cancellationToken).ConfigureAwait(false);
        return people.GetValueOrDefault(id);
    }

    /// <summary>The group with <paramref name="id"/>, or <see langword="null"/> when the directory does not know it.</summary>
    /// <param name="directory">The people directory.</param>
    /// <param name="id">The group's id.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    public static async ValueTask<DirectoryGroup?> FindGroupAsync(
        this IPeopleDirectory directory,
        string id,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(id);
        var groups = await directory.FindGroupsAsync([id], cancellationToken).ConfigureAwait(false);
        return groups.GetValueOrDefault(id);
    }

    /// <summary>
    /// The ids of the groups the person with <paramref name="personId"/> is in: empty when the person is in none, and
    /// when the directory does not know the person.
    /// </summary>
    /// <param name="directory">The people directory.</param>
    /// <param name="personId">The person's id, as <see cref="ICurrentUser.UserId"/> spells it.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    public static async ValueTask<IReadOnlyList<string>> GroupsOfAsync(
        this IPeopleDirectory directory,
        string personId,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(personId);
        var groups = await directory.GroupsOfAsync([personId], cancellationToken).ConfigureAwait(false);
        return groups.GetValueOrDefault(personId) ?? [];
    }
}
