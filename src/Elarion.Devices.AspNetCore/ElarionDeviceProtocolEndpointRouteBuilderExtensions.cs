using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Mime;
using System.Security.Claims;
using Elarion.Abstractions.Dispatch;
using Elarion.Connections.AspNetCore;
using Elarion.DeviceProtocol;
using Elarion.Devices;
using Elarion.Devices.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>Maps the device protocol (spec 0121): one address at which devices pair, connect, report and are told.</summary>
public static class ElarionDeviceProtocolEndpointRouteBuilderExtensions {
    /// <summary>
    /// Serves the device protocol at <paramref name="pattern"/>: a WebSocket with the subprotocol <c>elarion.device.v1</c>, and
    /// single JSON-RPC 2.0 requests by <c>POST</c> for devices that sleep.
    /// </summary>
    /// <remarks>
    /// Needs <c>AddAuthentication().AddElarionDevices()</c>, and <c>app.UseWebSockets()</c> before it for the links. It checks the
    /// device token itself, so neither the default scheme nor a fallback policy of the host applies. Put a rate limit on the
    /// returned builder: <c>devices.pair</c> is open to everybody who knows a code.
    /// </remarks>
    /// <param name="endpoints">The route builder.</param>
    /// <param name="pattern">The address, for example <c>/device</c>.</param>
    /// <param name="configure">Sets the limits.</param>
    /// <returns>A builder of conventions for both ways of calling.</returns>
    /// <example>
    /// <code>
    /// builder.Services.AddAuthentication().AddElarionDevices();
    /// // ...
    /// app.UseWebSockets();
    /// app.MapElarionDeviceProtocol("/device");
    /// </code>
    /// </example>
    public static IEndpointConventionBuilder MapElarionDeviceProtocol(this IEndpointRouteBuilder endpoints,
        [StringSyntax("Route")] string pattern, Action<ElarionDeviceProtocolOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        var options = new ElarionDeviceProtocolOptions();
        configure?.Invoke(options);
        options.Validate();
        if (endpoints.ServiceProvider.GetService<DeviceProtocolAuthentication>()?.Scheme is null)
            throw new InvalidOperationException(
                "MapElarionDeviceProtocol signs devices in with their scheme, which is not added: call "
                + "builder.Services.AddAuthentication().AddElarionDevices().");

        var group = endpoints.MapGroup(pattern);
        group.MapElarionConnectionSocket<DeviceLinkHandler>("", socket => {
            socket.Subprotocols.Add(DeviceProtocolNames.Subprotocol);
            socket.MaxMessageBytes = options.MaxMessageBytes;
            socket.ReceiveBufferBytes = 2 * 1024;
            socket.SingleConnectionPerPrincipal = true;
            socket.KeepAliveInterval = options.PingInterval;
            socket.KeepAliveTimeout = TimeSpan.FromSeconds(15);
        });
        // The AOT-safe RequestDelegate overload (ADR-0071).
        group.MapPost("", (RequestDelegate)PostAsync);
        group.MapGet("updates/{id}", (RequestDelegate)GetImageAsync);
        group.WithMetadata(options).AllowAnonymous().ExcludeFromDescription();
        return group;
    }

    private static async Task PostAsync(HttpContext context) {
        var options = context.GetEndpoint()!.Metadata.GetRequiredMetadata<ElarionDeviceProtocolOptions>();
        var ct = context.RequestAborted;
        if (await ReadBodyAsync(context.Request, options.MaxMessageBytes, ct) is not { } body) {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        var (request, refusal) = DeviceProtocolDispatcher.Read(body);
        // Whoever pairs has no credential yet, or one that ended; for everything else it comes before the message is looked at.
        var pairs = request?.Method == DeviceProtocolNames.Pair;
        var caller = new DeviceProtocolAuthentication.Caller();
        if (!pairs) {
            caller = await SignInAsync(context);
            if (caller.Principal is null) return;
        }

        byte[]? answer;
        if (request is null) answer = DeviceProtocolDispatcher.Write(refusal!);
        else {
            // A scope of its own: the middleware gave the request's scope whoever the default scheme found.
            await using var scope = context.RequestServices.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
            var identity = new DispatchScopeContext();
            identity.Set<ClaimsPrincipal>(caller.Principal ?? new ClaimsPrincipal(new ClaimsIdentity()));
            identity.Set(new CallerAddress(context.Connection.RemoteIpAddress));
            scope.ServiceProvider.SeedScope(identity);
            answer = await context.RequestServices.GetRequiredService<DeviceProtocolDispatcher>()
                .DispatchAsync(request, scope.ServiceProvider, new DeviceProtocolCall(options, caller.Device), ct);
        }

        // Firmware asks a proxy for nothing it should remember: an answer can hold a token or a configuration.
        context.Response.Headers.CacheControl = "no-store";
        if (answer is null) {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        context.Response.ContentType = MediaTypeNames.Application.Json;
        context.Response.ContentLength = answer.Length;
        await context.Response.Body.WriteAsync(answer, ct);
    }

    // The image of a release the device is offered, whole or from where its last download ended.
    private static async Task GetImageAsync(HttpContext context) {
        var ct = context.RequestAborted;
        if (await SignInAsync(context) is not { Device: { } device, Principal: { } principal }) return;
        await using var scope = context.RequestServices.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        // Its principal says which store the device is in.
        var identity = new DispatchScopeContext();
        identity.Set<ClaimsPrincipal>(principal);
        scope.ServiceProvider.SeedScope(identity);
        using var image = Guid.TryParse((string?)context.Request.RouteValues["id"], out var id)
                          && scope.ServiceProvider.GetService<IDeviceUpdates>() is { } updates
            ? await updates.OpenImageAsync(device.Id, id, ct)
            : null;
        if (image is null) {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.Headers.CacheControl = "no-store";
        await Results.Stream(image.Content, MediaTypeNames.Application.Octet,
            entityTag: new EntityTagHeaderValue($"\"{image.Sha256}\""), enableRangeProcessing: true).ExecuteAsync(context);
    }

    // Writes the refusal when the caller is no device that may go on.
    private static async ValueTask<DeviceProtocolAuthentication.Caller> SignInAsync(HttpContext context) {
        var caller = await context.RequestServices.GetRequiredService<DeviceProtocolAuthentication>().SignInAsync(context);
        if (caller.Principal is not null) return caller;
        context.Response.StatusCode = caller.Status;
        if (caller.RetryAfter is { } wait)
            context.Response.Headers.RetryAfter = ((int)wait.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        return caller;
    }

    // Null when it is larger than allowed.
    private static async ValueTask<ReadOnlyMemory<byte>?> ReadBodyAsync(HttpRequest request, int limit, CancellationToken ct) {
        if (request.ContentLength > limit) return null;
        using var body = new MemoryStream((int)(request.ContentLength ?? 0));
        var chunk = new byte[4096];
        while (await request.Body.ReadAsync(chunk, ct) is var read and > 0) {
            if (body.Length + read > limit) return null;
            body.Write(chunk, 0, read);
        }

        return body.GetBuffer().AsMemory(0, (int)body.Length);
    }
}
