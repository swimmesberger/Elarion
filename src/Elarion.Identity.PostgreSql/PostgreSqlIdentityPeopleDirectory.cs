using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Elarion.Identity.PostgreSql;

/// <summary>
/// The <see cref="IPeopleDirectory"/> over the Identity tables on the SQL session (ADR-0204, ADR-0288): a person is a row
/// of <c>users</c>, a group is a role, a person's groups are its <c>user_roles</c>. One statement per member, two for
/// <see cref="GroupsOfAsync"/>, whatever the number of ids.
/// </summary>
internal sealed class PostgreSqlIdentityPeopleDirectory(
    IdentitySession identitySession,
    IdentityTables tables,
    PeopleDirectoryName name) : IPeopleDirectory {
    private readonly ISqlStatementSession _db = identitySession.Session;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyDictionary<string, DirectoryPerson>> FindPeopleAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(ids);
        var spellings = Parse(ids);
        var people = new Dictionary<string, DirectoryPerson>(StringComparer.Ordinal);
        if (spellings.Count == 0) return people;

        var rows = await _db.QueryAsync<NamedRow>(
            $"SELECT id::text AS id, {name.Expression} AS name FROM {tables.Users} WHERE id = ANY({tables.Ids(spellings.Keys)})",
            cancellationToken).ConfigureAwait(false);
        foreach (var row in rows)
        foreach (var id in spellings[row.Id])
            people[id] = new DirectoryPerson { Id = id, Name = string.IsNullOrEmpty(row.Name) ? id : row.Name };

        return people;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyDictionary<string, DirectoryGroup>> FindGroupsAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(ids);
        var spellings = Parse(ids);
        var groups = new Dictionary<string, DirectoryGroup>(StringComparer.Ordinal);
        if (spellings.Count == 0) return groups;

        var rows = await _db.QueryAsync<NamedRow>(
            $"SELECT id::text AS id, name FROM {tables.Roles} WHERE id = ANY({tables.Ids(spellings.Keys)})",
            cancellationToken).ConfigureAwait(false);
        foreach (var row in rows)
        foreach (var id in spellings[row.Id])
            groups[id] = new DirectoryGroup { Id = id, Name = string.IsNullOrEmpty(row.Name) ? id : row.Name };

        return groups;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyDictionary<string, IReadOnlyList<string>>> GroupsOfAsync(
        IReadOnlyCollection<string> personIds,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(personIds);
        var spellings = Parse(personIds);
        var answer = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (spellings.Count == 0) return answer;

        // The people first, so that a known person in no role has an empty list and an unknown one is absent.
        var ids = tables.Ids(spellings.Keys);
        var known = await _db.QueryValuesAsync<string>(
            $"SELECT id::text FROM {tables.Users} WHERE id = ANY({ids})", cancellationToken).ConfigureAwait(false);
        if (known.Count == 0) return answer;

        var memberships = await _db.QueryAsync<MembershipRow>(
            $"SELECT user_id::text AS user_id, role_id::text AS role_id FROM {tables.UserRoles} WHERE user_id = ANY({ids})",
            cancellationToken).ConfigureAwait(false);
        var byUser = memberships.ToLookup(static row => row.UserId, static row => row.RoleId, StringComparer.Ordinal);
        foreach (var person in known) {
            IReadOnlyList<string> groups = [.. byUser[person].Order(StringComparer.Ordinal)];
            foreach (var id in spellings[person]) answer[id] = groups;
        }

        return answer;
    }

    // Each id that reads as a key, by the key's canonical text: two spellings of one key both get an answer.
    private Dictionary<string, List<string>> Parse(IReadOnlyCollection<string> ids) {
        var keys = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var id in ids) {
            if (tables.Canonical(id) is not { } key) continue;

            if (!keys.TryGetValue(key, out var spelled)) keys[key] = spelled = [];
            if (!spelled.Contains(id, StringComparer.Ordinal)) spelled.Add(id);
        }

        return keys;
    }
}

/// <summary>How the directory names a person: a SQL expression over the user table.</summary>
internal sealed record PeopleDirectoryName(SqlStatement Expression);
