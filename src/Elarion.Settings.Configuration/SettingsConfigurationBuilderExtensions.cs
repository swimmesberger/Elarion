using Elarion;
using Elarion.Settings;
using Elarion.Settings.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.Hosting;

/// <summary>Wires settings-backed <c>IConfiguration</c> onto a host builder.</summary>
public static class SettingsConfigurationBuilderExtensions {
    /// <summary>
    /// Adds the settings resolver's global effective values to the host's <c>IConfiguration</c> as a live-reloading
    /// <i>projection</i> (secrets are never projected), so
    /// <c>IConfiguration</c>/<c>IOptionsMonitor&lt;T&gt;</c> consumers (and the scheduler's <c>${...}</c>
    /// variable substitution) observe runtime changes. Ensures the settings foundation is registered (the
    /// in-process backend by default); call <c>AddElarionSqlSettings</c> (Elarion.Settings.Sql) as well to use the
    /// database backend. Only the <see cref="SettingsScope.Global"/> scope is surfaced — per-user settings are
    /// not app-wide configuration; read those through <see cref="ISettingsManager"/>. Register this provider
    /// <b>after</b> the application's other configuration sources so the projected effective values are not masked
    /// by a later provider for the same key. The provider is a projection: the resolver never reads it back, so it
    /// cannot pin a definition.
    /// <para>
    /// The <see cref="SettingsConfigurationRefresher"/> performs its initial load in its
    /// <c>StartAsync</c>, so it completes before subsequently-registered hosted services start. Call this
    /// method <b>before</b> registering any hosted service that reads settings-backed <c>${...}</c>
    /// configuration at start (for example the scheduler via <c>AddElarionScheduler</c>), so those services
    /// observe the stored values rather than empty defaults.
    /// </para>
    /// </summary>
    /// <param name="builder">The host builder.</param>
    /// <param name="bootSnapshot">
    /// A snapshot loaded before the host was built (<see cref="SettingsConfigurationSnapshot.LoadAsync"/>). The
    /// projection provider starts with it, so the pre-host values and the live values are one provider and a value
    /// that is later reset cannot linger.
    /// </param>
    public static TBuilder AddElarionSettingsConfiguration<TBuilder>(
        this TBuilder builder, SettingsProjection? bootSnapshot = null)
        where TBuilder : IHostApplicationBuilder {
        ArgumentNullException.ThrowIfNull(builder);

        // Ensure ISettingsStore + ISettingsChangeSource exist (TryAdd: a previously registered backend wins).
        builder.Services.AddElarionSettings();

        var source = new SettingsConfigurationSource(bootSnapshot?.Data);
        builder.Configuration.Add(source);

        // Share the provider instance the configuration system uses so the refresher pushes data into it.
        builder.Services.AddSingleton(source.Provider);
        builder.Services.AddHostedService<SettingsConfigurationRefresher>();

        return builder;
    }
}
