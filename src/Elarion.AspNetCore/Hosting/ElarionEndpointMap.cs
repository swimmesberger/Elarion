using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;

namespace Elarion.AspNetCore;

/// <summary>
/// The routes of the host's composed modules (ADR-0152): the generated composition registers one, and
/// <c>app.MapElarion()</c> maps it. The start check refuses to start a web host that never mapped it.
/// </summary>
/// <remarks>Registered by generated code; an application calls <c>app.MapElarion()</c>.</remarks>
public sealed class ElarionEndpointMap {
    private readonly Func<IEndpointRouteBuilder, IConfiguration, RouteGroupBuilder> _map;

    /// <summary>Creates the map over the generated mapping of the host's bootstrapper.</summary>
    /// <param name="map">Maps every composed module's routes into one prefix-less route group and returns it.</param>
    public ElarionEndpointMap(Func<IEndpointRouteBuilder, IConfiguration, RouteGroupBuilder> map) {
        ArgumentNullException.ThrowIfNull(map);
        _map = map;
    }

    /// <summary>Whether <c>app.MapElarion()</c> mapped the routes.</summary>
    public bool IsMapped { get; private set; }

    internal RouteGroupBuilder Map(IEndpointRouteBuilder endpoints, IConfiguration configuration) {
        if (IsMapped)
            throw new InvalidOperationException("MapElarion maps the host's routes once; it was called twice.");

        IsMapped = true;
        return _map(endpoints, configuration);
    }
}

/// <summary>
/// A package's routes that <c>app.MapElarion()</c> maps with the modules' (ADR-0152), for example the MCP endpoint or
/// the OpenAPI document. A package registers one from its default registration.
/// </summary>
public interface IElarionEndpointContributor {
    /// <summary>Maps the package's routes into <paramref name="endpoints"/>, the group <c>MapElarion</c> returns.</summary>
    /// <param name="endpoints">The route group of every Elarion route.</param>
    void Map(IEndpointRouteBuilder endpoints);
}
