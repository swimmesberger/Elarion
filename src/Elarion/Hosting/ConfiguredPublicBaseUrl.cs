using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.Configuration;

namespace Elarion.Hosting;

/// <summary>
/// The default <see cref="IPublicBaseUrl"/> (ADR-0205): the configuration value <c>PublicBaseUrl</c>, read once, in a
/// request and outside one alike; <see langword="null"/> when it is unset. A malformed value refuses the start
/// (<see cref="StartCheck"/>), so it answers <see langword="null"/> only for a host that bypassed the check.
/// </summary>
internal sealed class ConfiguredPublicBaseUrl(IConfiguration configuration) : IPublicBaseUrl {
    private readonly Uri? _value = Read(configuration);

    public Uri? Find() {
        return _value;
    }

    /// <summary>The value of <c>PublicBaseUrl</c> in <paramref name="configuration"/>, or <see langword="null"/>.</summary>
    internal static Uri? Read(IConfiguration configuration) {
        ArgumentNullException.ThrowIfNull(configuration);
        var value = configuration[PublicBaseUrl.ConfigurationKey];
        return string.IsNullOrWhiteSpace(value) || !PublicBaseUrl.TryParse(value, out var baseUrl, out _) ? null : baseUrl;
    }

    /// <summary>Refuses a host whose <c>PublicBaseUrl</c> is set and is not a public base URL.</summary>
    internal static string? StartCheck(IServiceProvider provider) {
        var value = provider.GetService(typeof(IConfiguration)) is IConfiguration configuration
            ? configuration[PublicBaseUrl.ConfigurationKey]
            : null;
        return string.IsNullOrWhiteSpace(value) || PublicBaseUrl.TryParse(value, out _, out var error) ? null : error;
    }
}
