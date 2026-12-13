using Elarion.Abstractions.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Elarion.AspNetCore;

/// <summary>
/// The <see cref="IPublicBaseUrl"/> of a web host (ADR-0205): the configuration value <c>PublicBaseUrl</c> when it is
/// set; else, in the Development environment and in a request, the request's scheme, host and path base as the host sees
/// them (after forwarded headers, when the host applies them). Outside Development an unset value answers
/// <see langword="null"/>, so a request's <c>Host</c> header never becomes a link.
/// </summary>
internal sealed class HttpPublicBaseUrl(
    IConfiguration configuration,
    IHostEnvironment environment,
    IHttpContextAccessor httpContextAccessor) : IPublicBaseUrl {
    private readonly Uri? _configured = Read(configuration);
    private readonly bool _fromRequest = environment.IsDevelopment();

    public Uri? Find() {
        if (_configured is not null) return _configured;
        if (!_fromRequest || httpContextAccessor.HttpContext?.Request is not { } request || !request.Host.HasValue)
            return null;

        return PublicBaseUrl.TryParse($"{request.Scheme}://{request.Host.Value}{request.PathBase.ToUriComponent()}",
            out var baseUrl, out _)
            ? baseUrl
            : null;
    }

    private static Uri? Read(IConfiguration configuration) {
        var value = configuration[PublicBaseUrl.ConfigurationKey];
        return string.IsNullOrWhiteSpace(value) || !PublicBaseUrl.TryParse(value, out var baseUrl, out _) ? null : baseUrl;
    }
}
