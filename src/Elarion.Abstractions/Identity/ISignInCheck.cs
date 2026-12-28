using System.Security.Claims;

namespace Elarion.Abstractions.Identity;

/// <summary>
/// Says which sign-ins no longer hold, so that the connections and streams they opened end (spec 0141, ADR-0290). There is
/// one per kind of credential: Elarion brings those for devices, app passwords, service accounts and ASP.NET Core Identity,
/// and an application with accounts of its own registers one with <c>AddElarionSignInCheck&lt;T&gt;()</c>.
/// </summary>
/// <remarks>
/// <para>
/// A sign-in holds as long as its credential and its account, looked up now, would let the same principal in with every role
/// it has. A check answers that from the data, never from what it was told: it is asked when something opens, after
/// <see cref="ISignIns.ChangedAsync"/>, and every 50 seconds while something is open. One check that names a principal is
/// enough to end what the principal has open.
/// </para>
/// <para>
/// It runs as the application, in a scope of its own and in the tenant of the principals it gets; under several tenants it
/// is asked once for each. One that throws, or does not answer within a few seconds, ends nothing and is asked again.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class AccountCheck(ISqlSession db) : ISignInCheck {
///     public async ValueTask&lt;IReadOnlyCollection&lt;ClaimsPrincipal&gt;&gt; FindEndedAsync(
///         IReadOnlyList&lt;ClaimsPrincipal&gt; principals, CancellationToken ct) {
///         var ids = principals.Select(p =&gt; p.FindFirstValue("sub")).OfType&lt;string&gt;().Distinct().ToArray();
///         var closed = await db.QueryAsync&lt;string&gt;(
///             $"SELECT user_id FROM accounts WHERE closed_at IS NOT NULL AND user_id = ANY({SqlArray.Of(ids)})", ct);
///         return principals.Where(p =&gt; closed.Contains(p.FindFirstValue("sub"))).ToArray();
///     }
/// }
/// </code>
/// </example>
public interface ISignInCheck {
    /// <summary>Returns those of <paramref name="principals"/> whose sign-in no longer holds.</summary>
    /// <param name="principals">
    /// Signed-in principals of any kind, as their authentication schemes made them. A person with several pages open is in it
    /// once for each.
    /// </param>
    /// <param name="cancellationToken">Cancelled when the answer is no longer waited for.</param>
    /// <returns>
    /// The same objects. One the check does not know is left out, and so is one whose sign-in holds: what is left out stays
    /// open.
    /// </returns>
    ValueTask<IReadOnlyCollection<ClaimsPrincipal>> FindEndedAsync(IReadOnlyList<ClaimsPrincipal> principals,
        CancellationToken cancellationToken);
}
