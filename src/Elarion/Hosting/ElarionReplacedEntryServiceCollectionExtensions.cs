using System.ComponentModel;
using Microsoft.Extensions.Configuration;

// Beside IServiceCollection, where the replaced call was written, so the old call finds this and its message.
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// The registration a host made before the composition entry (ADR-0152), kept only so the old call fails the build with
/// the name of the call that replaced it instead of a conversion error about its argument.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ElarionReplacedEntryServiceCollectionExtensions {
    private const string Message =
        "services.AddElarion(configuration) is replaced by the composition entry: call builder.AddElarion(elarion => "
        + "elarion.UsePostgreSql(connectionString)) on the application builder, then app.UseElarion() and "
        + "app.MapElarion(). See https://elarion.wimmesberger.dev/docs/capabilities/hosting";

    /// <summary>Replaced by <c>builder.AddElarion(elarion =&gt; …)</c>; a call fails the build.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration.</param>
    /// <returns>Never returns.</returns>
    [Obsolete(Message, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static IServiceCollection AddElarion(this IServiceCollection services, IConfiguration configuration) {
        throw new NotSupportedException(Message);
    }
}
