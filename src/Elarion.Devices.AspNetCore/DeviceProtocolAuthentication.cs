using System.Security.Claims;
using Elarion.Abstractions.MultiTenancy;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Elarion.Devices.AspNetCore;

/// <summary>
/// Signs a device in at the protocol's address by its scheme, whatever the default scheme and the fallback policy of the host
/// are (spec 0121, FR-024, FR-025, FR-038).
/// </summary>
internal sealed class DeviceProtocolAuthentication(
    IOptions<AuthenticationOptions> authentication,
    ILogger<DeviceProtocolAuthentication> logger) {
    private static readonly TimeSpan StoreRetry = TimeSpan.FromSeconds(30);

    /// <summary>The name <c>AddElarionDevices</c> gave the scheme; null when nobody added it.</summary>
    public string? Scheme { get; } = authentication.Value.Schemes
        .FirstOrDefault(static scheme => scheme.HandlerType == typeof(DeviceAuthenticationHandler))?.Name;

    /// <summary>Answers the device that calls, or the status it is refused with; it has set the headers of that.</summary>
    public async ValueTask<Caller> SignInAsync(HttpContext context, CancellationToken cancellationToken) {
        // Without a credential of this form the scheme may forward to the one of people, who have no business here.
        if (!DeviceBearer.TryRead(context.Request, out _, out _)) return Unauthorized(context, "Bearer");

        var result = await context.AuthenticateAsync(Scheme).ConfigureAwait(false);
        if (ReferenceEquals(result.Failure, DeviceAuthenticationHandler.Blocked.Failure))
            return new Caller { Status = StatusCodes.Status403Forbidden };
        if (!result.Succeeded || result.Properties.GetParameter<DeviceIdentity>(DeviceAuthenticationHandler.DeviceParameter) is not { } device)
            return Unauthorized(context, "Bearer error=\"invalid_token\"");
        if (!await CanBeServedAsync(context, device, cancellationToken).ConfigureAwait(false))
            return new Caller { Status = StatusCodes.Status503ServiceUnavailable, RetryAfter = StoreRetry };

        return new Caller { Principal = result.Principal, Device = device };
    }

    private static Caller Unauthorized(HttpContext context, string challenge) {
        context.Response.Headers[HeaderNames.WWWAuthenticate] = challenge;
        return new Caller { Status = StatusCodes.Status401Unauthorized };
    }

    // Under a store per tenant the tenant can be suspended or its store behind: the device is to come back, not to be told
    // that something it did failed.
    private async ValueTask<bool> CanBeServedAsync(HttpContext context, DeviceIdentity device,
        CancellationToken cancellationToken) {
        var services = context.RequestServices;
        if (device.TenantId is null || services.GetService<IStoreLoop>() is null) return true;

        await using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        try {
            using var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(device.TenantId);
            await scope.ServiceProvider.GetRequiredService<IDeviceOpenWorkStore>()
                .FindConfigurationAsync(device.Id, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
            logger.LogWarning(ex, "Device {DeviceId} is asked to come back: the store of its tenant is not available.", device.Id);
            return false;
        }
    }

    /// <summary>A device, or the status of a refusal.</summary>
    internal readonly record struct Caller {
        public ClaimsPrincipal? Principal { get; init; }

        public DeviceIdentity? Device { get; init; }

        public int Status { get; init; }

        public TimeSpan? RetryAfter { get; init; }
    }
}
