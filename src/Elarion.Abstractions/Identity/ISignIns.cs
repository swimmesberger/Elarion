namespace Elarion.Abstractions.Identity;

/// <summary>
/// Tells every node that something about a principal's sign-in changed (spec 0141, ADR-0290): what the principal has open is
/// asked about at once, and not within the minute it takes otherwise. A scoped service.
/// </summary>
/// <remarks>
/// It ends nothing by itself: the registered <see cref="ISignInCheck"/>s decide from the data, so a call too many costs a
/// read. Elarion calls it for the changes it makes itself (<c>IAppPasswords</c>, <c>IServiceAccounts</c>, <c>IDevices</c>).
/// </remarks>
/// <example>
/// <code>
/// await db.ExecuteAsync($"UPDATE accounts SET closed_at = {now} WHERE user_id = {command.UserId}", ct);
/// await signIns.ChangedAsync(command.UserId, ct);
/// </code>
/// </example>
public interface ISignIns {
    /// <summary>
    /// Has the checks asked again about what <paramref name="userId"/> has open, on every node. In a handler it takes effect
    /// once the handler succeeded and its unit of work committed, and not at all after a failure; without a unit of work, at once.
    /// </summary>
    /// <param name="userId">The principal's id, as <see cref="ICurrentUser.UserId"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="InvalidOperationException">
    /// A unit of work is open that no handler of the scope owns, so nothing says when it committed: call this after its commit.
    /// </exception>
    ValueTask ChangedAsync(string userId, CancellationToken cancellationToken = default);
}
