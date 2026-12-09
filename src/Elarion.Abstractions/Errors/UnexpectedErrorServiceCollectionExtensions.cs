using System.Diagnostics;
using Elarion.Abstractions;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registration for <see cref="UnexpectedErrorOptions"/>.</summary>
public static class UnexpectedErrorServiceCollectionExtensions {
    /// <summary>
    /// Configures the answer every transport gives for an unexpected exception (see
    /// <see cref="UnexpectedErrorOptions"/>). Calls accumulate in registration order, so a later call overrides only
    /// the hooks it sets.
    /// </summary>
    public static IServiceCollection ConfigureElarionUnexpectedErrors(
        this IServiceCollection services,
        Action<UnexpectedErrorOptions> configure) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddSingleton(new UnexpectedErrorConfigurator(configure));
        services.TryAddSingleton(static sp => {
            var options = new UnexpectedErrorOptions();
            foreach (var configurator in sp.GetServices<UnexpectedErrorConfigurator>())
                configurator.Configure(options);

            return options;
        });

        return services;
    }

    // One registration per ConfigureElarionUnexpectedErrors call, applied in order when the options materialize.
    private sealed class UnexpectedErrorConfigurator(Action<UnexpectedErrorOptions> configure) {
        public void Configure(UnexpectedErrorOptions options) {
            configure(options);
        }
    }
}
