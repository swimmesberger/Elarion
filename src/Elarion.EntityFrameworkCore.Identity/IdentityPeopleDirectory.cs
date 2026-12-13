using System.Globalization;
using System.Linq.Expressions;
using Elarion.Abstractions.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Elarion.EntityFrameworkCore.Identity;

/// <summary>
/// The <see cref="IPeopleDirectory"/> over the ASP.NET Core Identity tables (ADR-0204): a person is a row of
/// <c>users</c>, named by its user name or by <see cref="IdentityPeopleDirectoryOptions{TUser}.Name"/>; a group is a
/// role, identified by the role's id and named by its name; a person's groups are its <c>user_roles</c>.
/// </summary>
/// <remarks>
/// <para>
/// Ids are read as <typeparamref name="TKey"/> in the invariant culture; one that does not parse is unknown, as is one
/// no row has. The answer is keyed by the id as the caller spelled it. A person's id is formatted the way Identity's
/// <c>UserManager.GetUserIdAsync</c> formats it, which is the <c>ICurrentUser.UserId</c> a stock host sees.
/// </para>
/// <para>
/// It reads through <typeparamref name="TDbContext"/> as the scope resolves it, so it sees what that context sees: the
/// tenant's store under a store per tenant, the host's query filters on users and roles under rows per tenant. Each
/// member runs one statement, two for <see cref="GroupsOfAsync"/>, whatever the number of ids.
/// </para>
/// <para>
/// A host whose groups are not its roles, or whose people are not its Identity users, registers its own directory
/// instead.
/// </para>
/// </remarks>
/// <typeparam name="TDbContext">The context that maps the Identity model.</typeparam>
/// <typeparam name="TUser">The user entity.</typeparam>
/// <typeparam name="TRole">The role entity.</typeparam>
/// <typeparam name="TKey">The Identity key type.</typeparam>
public sealed class IdentityPeopleDirectory<TDbContext, TUser, TRole, TKey>(
    TDbContext dbContext,
    IdentityPeopleDirectoryOptions<TUser> options) : IPeopleDirectory
    where TDbContext : DbContext
    where TUser : IdentityUser<TKey>
    where TRole : IdentityRole<TKey>
    where TKey : IEquatable<TKey>, IParsable<TKey> {
    /// <inheritdoc />
    public async ValueTask<IReadOnlyDictionary<string, DirectoryPerson>> FindPeopleAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(ids);
        var spellings = Parse(ids);
        if (spellings.Count == 0)
            return Empty<DirectoryPerson>();

        var keys = spellings.Keys.ToList();
        var rows = await dbContext.Set<TUser>()
            .AsNoTracking()
            .Where(user => keys.Contains(user.Id))
            .Select(options.Projection<TKey>())
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var people = new Dictionary<string, DirectoryPerson>(StringComparer.Ordinal);
        foreach (var row in rows) {
            if (!spellings.TryGetValue(row.Id, out var spelled))
                continue;

            foreach (var id in spelled)
                people[id] = new DirectoryPerson { Id = id, Name = string.IsNullOrEmpty(row.Name) ? id : row.Name };
        }

        return people;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyDictionary<string, DirectoryGroup>> FindGroupsAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(ids);
        var spellings = Parse(ids);
        if (spellings.Count == 0)
            return Empty<DirectoryGroup>();

        var keys = spellings.Keys.ToList();
        var rows = await dbContext.Set<TRole>()
            .AsNoTracking()
            .Where(role => keys.Contains(role.Id))
            .Select(role => new { role.Id, role.Name })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var groups = new Dictionary<string, DirectoryGroup>(StringComparer.Ordinal);
        foreach (var row in rows) {
            if (!spellings.TryGetValue(row.Id, out var spelled))
                continue;

            foreach (var id in spelled)
                groups[id] = new DirectoryGroup { Id = id, Name = string.IsNullOrEmpty(row.Name) ? id : row.Name };
        }

        return groups;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyDictionary<string, IReadOnlyList<string>>> GroupsOfAsync(
        IReadOnlyCollection<string> personIds,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(personIds);
        var spellings = Parse(personIds);
        if (spellings.Count == 0)
            return Empty<IReadOnlyList<string>>();

        var keys = spellings.Keys.ToList();
        // The people first, so a known person in no role maps to an empty list and a person the context does not see
        // (another tenant's) is absent even if its memberships are visible.
        var known = await dbContext.Set<TUser>()
            .AsNoTracking()
            .Where(user => keys.Contains(user.Id))
            .Select(user => user.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (known.Count == 0)
            return Empty<IReadOnlyList<string>>();

        // Joined with the roles, so a role the context does not see is no group of anyone's.
        var memberships = await dbContext.Set<IdentityUserRole<TKey>>()
            .AsNoTracking()
            .Where(membership => known.Contains(membership.UserId))
            .Join(
                dbContext.Set<TRole>(),
                membership => membership.RoleId,
                role => role.Id,
                (membership, role) => new { membership.UserId, RoleId = role.Id })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var byUser = memberships
            .GroupBy(static membership => membership.UserId)
            .ToDictionary(
                static group => group.Key,
                static group => group
                    .Select(static membership => Format(membership.RoleId))
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .ToList());

        var answer = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var key in known) {
            IReadOnlyList<string> groups = byUser.TryGetValue(key, out var list) ? list : [];
            foreach (var id in spellings[key])
                answer[id] = groups;
        }

        return answer;
    }

    // Each id that reads as a key, by key: two spellings of one key (a Guid in either case) both get an answer.
    private static Dictionary<TKey, List<string>> Parse(IReadOnlyCollection<string> ids) {
        var keys = new Dictionary<TKey, List<string>>();
        foreach (var id in ids) {
            if (id is null || !TKey.TryParse(id, CultureInfo.InvariantCulture, out var key) || key is null)
                continue;

            if (!keys.TryGetValue(key, out var spelled)) {
                spelled = [];
                keys[key] = spelled;
            }

            if (!spelled.Contains(id, StringComparer.Ordinal))
                spelled.Add(id);
        }

        return keys;
    }

    // As Identity's UserManager.ConvertIdToString spells a key.
    private static string Format(TKey key) {
        return Convert.ToString(key, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static IReadOnlyDictionary<string, T> Empty<T>() {
        return new Dictionary<string, T>(0, StringComparer.Ordinal);
    }
}

/// <summary>How <see cref="IdentityPeopleDirectory{TDbContext,TUser,TRole,TKey}"/> names a person.</summary>
/// <typeparam name="TUser">The user entity.</typeparam>
public sealed class IdentityPeopleDirectoryOptions<TUser>
    where TUser : class {
    private LambdaExpression? _projection;

    /// <summary>
    /// The person's display name, as a query over the user entity; the user name by default. A person whose name reads
    /// <see langword="null"/> or empty is named by its id.
    /// </summary>
    /// <example>
    /// <code>
    /// services.AddElarionIdentityPeopleDirectory&lt;AppDbContext, ApplicationUser, ApplicationRole, Guid&gt;(
    ///     user =&gt; user.DisplayName ?? user.UserName);
    /// </code>
    /// </example>
    public required Expression<Func<TUser, string?>> Name { get; init; }

    // The id and the name in one projection, built once from Name.
    internal Expression<Func<TUser, NamedKey<TKey>>> Projection<TKey>()
        where TKey : IEquatable<TKey> {
        if (_projection is Expression<Func<TUser, NamedKey<TKey>>> built)
            return built;

        var user = Name.Parameters[0];
        var id = typeof(IdentityUser<TKey>).GetProperty(nameof(IdentityUser<TKey>.Id))!;
        var projection = Expression.Lambda<Func<TUser, NamedKey<TKey>>>(
            Expression.MemberInit(
                Expression.New(typeof(NamedKey<TKey>)),
                Expression.Bind(typeof(NamedKey<TKey>).GetProperty(nameof(NamedKey<TKey>.Id))!,
                    Expression.Property(user, id)),
                Expression.Bind(typeof(NamedKey<TKey>).GetProperty(nameof(NamedKey<TKey>.Name))!, Name.Body)),
            user);
        _projection = projection;
        return projection;
    }
}

/// <summary>A row's key and display name, as the directory projects them.</summary>
internal sealed class NamedKey<TKey> {
    public TKey Id { get; set; } = default!;

    public string? Name { get; set; }
}
