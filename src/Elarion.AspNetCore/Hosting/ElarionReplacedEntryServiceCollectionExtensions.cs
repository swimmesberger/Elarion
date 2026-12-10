using System.ComponentModel;
using Elarion.Identity;

// Beside IServiceCollection, where the replaced call was written, so the old call finds this and its message.
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// The current-user registration a host made before the composition entry (ADR-0152), kept only so the old call fails
/// the build with the name of the call that replaced it.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ElarionAspNetCoreReplacedEntryServiceCollectionExtensions {
    private const string Message =
        "services.AddElarionCurrentUser(…) is replaced by the composition entry, which registers the claims current "
        + "user: configure its claims with builder.AddElarion(elarion => elarion.UseCurrentUser(user => …)) and seed it "
        + "with app.UseElarion(). See https://elarion.wimmesberger.dev/docs/capabilities/hosting";

    /// <summary>Replaced by <c>elarion.UseCurrentUser(…)</c> in <c>builder.AddElarion(…)</c>; a call fails the build.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">The claim types.</param>
    /// <returns>Never returns.</returns>
    [Obsolete(Message, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static IServiceCollection AddElarionCurrentUser(
        this IServiceCollection services,
        Action<ClaimsCurrentUserOptions>? configure = null) {
        throw new NotSupportedException(Message);
    }
}
