using System.Diagnostics.CodeAnalysis;

namespace Elarion.AppPasswords;

/// <summary>
/// What uses an app password for its owner, such as an agent session or a build job, in the application's own words
/// (ADR-0266). It says who made a request and grants nothing: the request runs as the owner, with the owner's permissions
/// cut to the app password's scope. Elarion stores and compares it, and does not check that it exists.
/// </summary>
/// <remarks>
/// It is as true as the code that sets it. Where it records who wrote something, decide it on the server, and never copy it
/// from what a client claims about itself.
/// </remarks>
/// <example>
/// <code>
/// var issued = await appPasswords.CreateAsync(user.UserId, "Coding session", AppPasswordScope.Api(permission),
///     new AppPasswordCreateOptions {
///         Holder = new AppPasswordHolder("agent-session", session.Id.ToString()),
///         ExpiresAt = clock.GetUtcNow().AddHours(8),
///     }, ct);
/// // in a handler such a request reaches
/// AppPasswordHolder? holder = user.GetAppPasswordHolder();
/// </code>
/// </example>
public sealed record AppPasswordHolder {
    /// <summary>The longest <see cref="Kind"/>: 64 characters.</summary>
    public const int MaxKindLength = 64;

    /// <summary>The longest <see cref="Id"/>: 256 characters.</summary>
    public const int MaxIdLength = 256;

    /// <summary>A holder of the application's.</summary>
    /// <param name="kind">
    /// What it is, such as <c>agent-session</c>: 1 to <see cref="MaxKindLength"/> lowercase ASCII letters, digits or
    /// <c>-</c>, and neither <c>user</c> nor <c>service-account</c>, which name kinds of owners.
    /// </param>
    /// <param name="id">Which one: 1 to <see cref="MaxIdLength"/> printable ASCII characters without spaces.</param>
    /// <exception cref="ArgumentException"><paramref name="kind"/> or <paramref name="id"/> is anything else.</exception>
    public AppPasswordHolder(string kind, string id) {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(id);
        if (!IsKind(kind))
            throw new ArgumentException(
                $"The kind of an app password holder must be 1 to {MaxKindLength} lowercase ASCII letters, digits or '-', "
                + $"and neither '{AppPasswordClaimTypes.UserKind}' nor '{AppPasswordClaimTypes.ServiceAccountKind}'.",
                nameof(kind));
        if (!IsId(id))
            throw new ArgumentException(
                $"The id of an app password holder must be 1 to {MaxIdLength} printable ASCII characters without spaces.",
                nameof(id));
        Kind = kind;
        Id = id;
    }

    /// <summary>What it is, such as <c>agent-session</c> or <c>build-job</c>.</summary>
    public string Kind { get; }

    /// <summary>Which one it is: the application's own id.</summary>
    public string Id { get; }

    /// <summary>
    /// The holder that <paramref name="kind"/> and <paramref name="id"/> name, where a refusal is no exception: input, a
    /// stored row, claims.
    /// </summary>
    /// <param name="kind">What it is.</param>
    /// <param name="id">Which one.</param>
    /// <param name="holder">The holder; null when this returns <see langword="false"/>.</param>
    /// <returns><see langword="false"/> when one is null or the constructor would refuse it.</returns>
    public static bool TryCreate(string? kind, string? id, [NotNullWhen(true)] out AppPasswordHolder? holder) {
        holder = kind is not null && id is not null && IsKind(kind) && IsId(id) ? new AppPasswordHolder(kind, id) : null;
        return holder is not null;
    }

    private static bool IsKind(string kind) {
        return kind.Length is > 0 and <= MaxKindLength
               && kind is not (AppPasswordClaimTypes.UserKind or AppPasswordClaimTypes.ServiceAccountKind)
               && AppPasswordScope.IsName(kind);
    }

    private static bool IsId(string id) {
        return id.Length is > 0 and <= MaxIdLength && AppPasswordScope.IsArgument(id);
    }
}
