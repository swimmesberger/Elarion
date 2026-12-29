using Elarion.Abstractions.Modules;

namespace Elarion.Abstractions.Identity;

/// <summary>
/// The host's answers about the people and groups a module knows by id: their display names, and which groups each
/// person is in (ADR-0204). A module stores ids (the <see cref="ICurrentUser.UserId"/> of whoever acted, the target of
/// a grant) and asks here when it shows them, so it never models users or groups of its own.
/// </summary>
/// <remarks>
/// <para>
/// <b>Batch first.</b> Every member takes many ids and answers in one call: a page asks once, however many rows it
/// shows. <see cref="PeopleDirectoryExtensions"/> adds single-id lookups over the same members.
/// </para>
/// <para>
/// <b>Ids are strings.</b> A person's id is the one <see cref="ICurrentUser.UserId"/> gives for that person; a group's id
/// is the host's. People and groups are asked for separately, so their ids may overlap. An id the directory does not
/// know, or cannot read, is absent from the answer: a deleted account, a person of another tenant, a string that is no
/// key. Nothing throws for it, and no name is invented; the module decides what to show.
/// </para>
/// <para>
/// <b>A person is any principal the host names</b>, a service account or an app that signs in included. A person's
/// groups are every group it counts as a member of, nested groups included, as the host defines membership.
/// </para>
/// <para>
/// <b>In the scope's tenant.</b> The directory is resolved in the module's scope and answers in that scope's tenant; a
/// person or group of another tenant is unknown.
/// </para>
/// <para>
/// It is a <b>shared port</b>: a required port no module owns. Every module that injects it requires it, and the host
/// refuses to start without exactly one implementation, naming each such module (ADR-0153). The host implements it
/// over its own accounts, or registers the one over the ASP.NET Core Identity tables with
/// <c>AddElarionPostgreSqlIdentityPeopleDirectory</c> (<c>Elarion.Identity.PostgreSql</c>). Elarion registers none by
/// default.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var names = await people.FindPeopleAsync([.. rows.Select(r =&gt; r.OwnerId)], ct);
/// var owner = names.TryGetValue(row.OwnerId, out var person) ? person.Name : row.OwnerId;
/// </code>
/// </example>
[RequiredPort]
public interface IPeopleDirectory {
    /// <summary>The people among <paramref name="ids"/> the directory knows, keyed by id.</summary>
    /// <param name="ids">The ids of people, as <see cref="ICurrentUser.UserId"/> spells them; duplicates and an empty set are allowed.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    ValueTask<IReadOnlyDictionary<string, DirectoryPerson>> FindPeopleAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken);

    /// <summary>The groups among <paramref name="ids"/> the directory knows, keyed by id.</summary>
    /// <param name="ids">The ids of groups; duplicates and an empty set are allowed.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    ValueTask<IReadOnlyDictionary<string, DirectoryGroup>> FindGroupsAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken);

    /// <summary>
    /// The ids of the groups each known person among <paramref name="personIds"/> is in, keyed by person; a known
    /// person in no group maps to an empty list.
    /// </summary>
    /// <param name="personIds">The ids of people; duplicates and an empty set are allowed.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    ValueTask<IReadOnlyDictionary<string, IReadOnlyList<string>>> GroupsOfAsync(
        IReadOnlyCollection<string> personIds,
        CancellationToken cancellationToken);
}

/// <summary>A person as <see cref="IPeopleDirectory"/> names it.</summary>
public sealed record DirectoryPerson {
    /// <summary>The person's id, as <see cref="ICurrentUser.UserId"/> spells it.</summary>
    public required string Id { get; init; }

    /// <summary>How the person is shown ("Jane Doe").</summary>
    public required string Name { get; init; }
}

/// <summary>A group as <see cref="IPeopleDirectory"/> names it.</summary>
public sealed record DirectoryGroup {
    /// <summary>The group's id, as the host spells it.</summary>
    public required string Id { get; init; }

    /// <summary>How the group is shown ("Finance").</summary>
    public required string Name { get; init; }
}
