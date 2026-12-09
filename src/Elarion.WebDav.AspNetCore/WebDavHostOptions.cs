using Elarion.AspNetCore;
using Elarion.AspNetCore.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Elarion.WebDav.AspNetCore;

/// <summary>The options of <see cref="WebDavEndpointRouteBuilderExtensions.MapElarionDav"/>.</summary>
public sealed class WebDavHostOptions {
    /// <summary>
    /// The name of the app-password scheme of <c>Elarion.AppPasswords.AspNetCore</c>, <c>ElarionAppPassword</c>: the DAV
    /// routes' default scheme.
    /// </summary>
    public const string AppPasswordScheme = "ElarionAppPassword";

    /// <summary>
    /// The authentication schemes the DAV route group accepts, and only these (spec 0006 FR-033): an app password then
    /// authenticates no other endpoint, and the application's browser credential no DAV request. Default the app-password
    /// scheme.
    /// </summary>
    public IList<string> AuthenticationSchemes { get; } = new List<string> { AppPasswordScheme };

    /// <summary>Whether <c>/.well-known/{protocol}</c> (RFC 6764) is mapped at the application root. Default true.</summary>
    public bool MapWellKnown { get; set; } = true;
}
