using Elarion.Abstractions.Hosting;

namespace Elarion.AppPasswords;

/// <summary>
/// Where app passwords are kept (ADR-0111). <c>AddElarionPostgreSqlAppPasswords</c> registers the durable store on the
/// application's database, with or without EF Core, <c>AddElarionInMemoryAppPasswordStore()</c> one for tests. An application whose
/// credentials live elsewhere replaces the scheme's credential check instead and needs no store.
/// </summary>
/// <remarks>
/// A store that serves service accounts implements <see cref="IServiceAccountStore"/> as well. One that does not returns
/// no <see cref="AppPasswordRecord.ServiceAccount"/>, so a service account's app password is refused (ADR-0256).
/// </remarks>
[UsesCapability(ElarionCapability.AppPasswords)]
public interface IAppPasswordStore {
    /// <summary>
    /// Adds <paramref name="record"/> unless its owner already holds <paramref name="maxPerOwner"/> app passwords that were
    /// not replaced. Counted are only those of its class: the ones with an <see cref="AppPasswordRecord.Holder"/> for a record
    /// that has one, the ones without for a record that has none (ADR-0266). The check and the insert are one atomic step, so concurrent creations on several nodes cannot pass the
    /// cap. The owner's app passwords that expired at or before the record's <see cref="AppPasswordRecord.CreatedAt"/> are
    /// removed first, in the same step, so they do not count (spec 0081, FR-005); a store that keeps them counts them, which
    /// refuses sooner, never later.
    /// </summary>
    /// <returns>
    /// <see cref="AppPasswordStoreOutcome.Stored"/>, <see cref="AppPasswordStoreOutcome.LimitReached"/>,
    /// <see cref="AppPasswordStoreOutcome.NotFound"/> when the owner is a service account that does not exist, or
    /// <see cref="AppPasswordStoreOutcome.Refused"/> when it is one that refuses app passwords.
    /// </returns>
    ValueTask<AppPasswordStoreOutcome> AddAsync(AppPasswordRecord record, int maxPerOwner,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts <paramref name="successor"/> in the place of the app password <paramref name="id"/> of the same owner, as one
    /// atomic step, so of several concurrent rotations of one app password exactly one succeeds. The owner's expired app
    /// passwords are removed as <see cref="AddAsync"/> does.
    /// </summary>
    /// <remarks>
    /// With a <paramref name="validUntil"/>, the replaced one keeps verifying until then, or until its own expiry when that is
    /// sooner: it gets the successor's creation time as its <see cref="AppPasswordRecord.ReplacedAt"/>, and it and every one
    /// that named it as <see cref="AppPasswordRecord.ReplacedById"/> name the successor. Without one, all of these are
    /// deleted.
    /// </remarks>
    /// <param name="id">The app password to replace.</param>
    /// <param name="successor">The one that takes its place.</param>
    /// <param name="validUntil">The end of the overlap; null for none.</param>
    /// <param name="maxReplaced">
    /// The most replaced app passwords the owner may hold, the new one included, counted by class as <see cref="AddAsync"/>
    /// does.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// <see cref="AppPasswordStoreOutcome.Stored"/>, <see cref="AppPasswordStoreOutcome.LimitReached"/>,
    /// <see cref="AppPasswordStoreOutcome.AlreadyReplaced"/>, <see cref="AppPasswordStoreOutcome.NotFound"/> when the
    /// owner has no app password with that id, or <see cref="AppPasswordStoreOutcome.Refused"/> when the owner is a service
    /// account that refuses app passwords.
    /// </returns>
    ValueTask<AppPasswordStoreOutcome> ReplaceAsync(Guid id, AppPasswordRecord successor, DateTimeOffset? validUntil,
        int maxReplaced, CancellationToken cancellationToken = default);

    /// <summary>Lists the app passwords of <paramref name="owner"/>, oldest first.</summary>
    ValueTask<IReadOnlyList<AppPasswordInfo>> ListAsync(AppPasswordOwner owner, CancellationToken cancellationToken = default);

    /// <summary>Lists the app passwords <paramref name="query"/> asks for, whoever owns them, by id.</summary>
    ValueTask<IReadOnlyList<AppPasswordInfo>> ListAllAsync(AppPasswordQuery query, CancellationToken cancellationToken = default);

    /// <summary>The app password <paramref name="id"/> if it belongs to <paramref name="owner"/>, or null.</summary>
    ValueTask<AppPasswordInfo?> FindAsync(AppPasswordOwner owner, Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the app password <paramref name="id"/>, and those it replaced, if it belongs to <paramref name="owner"/>;
    /// with a null <paramref name="owner"/>, whoever it belongs to.
    /// </summary>
    /// <returns>Whose app password was deleted; null when none was.</returns>
    ValueTask<AppPasswordOwner?> RemoveAsync(AppPasswordOwner? owner, Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes every app password with <paramref name="holder"/> that belongs to <paramref name="owner"/>, replaced ones
    /// included; with a null <paramref name="owner"/>, whoever it belongs to (ADR-0266).
    /// </summary>
    /// <returns>The owner of each one that was deleted, so an owner of several is in it several times.</returns>
    ValueTask<IReadOnlyList<AppPasswordOwner>> RemoveHeldAsync(AppPasswordOwner? owner, AppPasswordHolder holder,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds the app password whose secret has <paramref name="hash"/>, with its
    /// <see cref="AppPasswordRecord.ServiceAccount"/> when one owns it.
    /// </summary>
    ValueTask<AppPasswordRecord?> FindByHashAsync(string hash, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds the app passwords with these <paramref name="ids"/>, each as <see cref="FindByHashAsync"/> does, in one read: which
    /// of those that opened a connection or a stream still sign in (spec 0141). An id without an app password is left out.
    /// </summary>
    ValueTask<IReadOnlyList<AppPasswordRecord>> FindManyAsync(IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the last use of <paramref name="id"/> to <paramref name="usedAt"/> when it is unset or earlier than
    /// <paramref name="staleBefore"/>, as one conditional write, so concurrent requests on several nodes write it once.
    /// </summary>
    ValueTask TouchAsync(Guid id, DateTimeOffset usedAt, DateTimeOffset staleBefore,
        CancellationToken cancellationToken = default);
}

/// <summary>What an <see cref="IAppPasswordStore"/> did with a new app password.</summary>
public enum AppPasswordStoreOutcome {
    /// <summary>It was stored.</summary>
    Stored = 0,

    /// <summary>The owner holds as many as it may; nothing changed.</summary>
    LimitReached = 1,

    /// <summary>The service account, or the app password to replace, does not exist; nothing changed.</summary>
    NotFound = 2,

    /// <summary>The app password to replace was replaced already; nothing changed.</summary>
    AlreadyReplaced = 3,

    /// <summary>The owner is a service account that refuses app passwords; nothing changed.</summary>
    Refused = 4,
}
