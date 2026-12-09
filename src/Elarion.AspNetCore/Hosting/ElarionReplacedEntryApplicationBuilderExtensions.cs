using System.ComponentModel;

// Beside IApplicationBuilder, where the replaced call was written, so the old call finds this and its message.
// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>
/// The request-pipeline call a host made before the composition entry (ADR-0152), kept only so the old call fails the
/// build with the name of the call that replaced it.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ElarionReplacedEntryApplicationBuilderExtensions {
    private const string Message =
        "app.UseElarionCurrentUser() is replaced by app.UseElarion(), after UseAuthentication(); compose the host with "
        + "builder.AddElarion(elarion => …) and map it with app.MapElarion(). See "
        + "https://elarion.wimmesberger.dev/docs/capabilities/hosting";

    /// <summary>Replaced by <c>app.UseElarion()</c>; a call fails the build.</summary>
    /// <param name="app">The application builder.</param>
    /// <returns>Never returns.</returns>
    [Obsolete(Message, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static IApplicationBuilder UseElarionCurrentUser(this IApplicationBuilder app) {
        throw new NotSupportedException(Message);
    }
}
