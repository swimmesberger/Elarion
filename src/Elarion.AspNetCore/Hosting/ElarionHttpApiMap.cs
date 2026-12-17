using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;

namespace Elarion.AspNetCore;

/// <summary>
/// The HTTP APIs the host's composed modules declare with <c>[HttpApi]</c> (ADR-0233): the generated composition
/// registers one when a route belongs to an HTTP API, and <c>app.MapElarionHttpApi(name, prefix)</c> maps each. The start
/// check refuses to start a web host that left one unmapped.
/// </summary>
/// <remarks>Registered by generated code; an application calls <c>app.MapElarionHttpApi(name, prefix)</c>.</remarks>
public sealed class ElarionHttpApiMap {
    private readonly Action<IEndpointRouteBuilder, IConfiguration, string> _map;
    private readonly HashSet<string> _mapped = new(StringComparer.Ordinal);

    /// <summary>Creates the map over the generated mapping of the host's bootstrapper.</summary>
    /// <param name="names">The declared HTTP APIs.</param>
    /// <param name="map">Maps the routes of the HTTP API it is given into the route builder, the HTTP API's group.</param>
    public ElarionHttpApiMap(IReadOnlyList<string> names, Action<IEndpointRouteBuilder, IConfiguration, string> map) {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(map);
        Names = names;
        _map = map;
    }

    /// <summary>The declared HTTP APIs, in ordinal order.</summary>
    public IReadOnlyList<string> Names { get; }

    /// <summary>The declared HTTP APIs the host has not mapped yet.</summary>
    public IReadOnlyList<string> Unmapped {
        get {
            lock (_mapped) return [.. Names.Where(name => !_mapped.Contains(name))];
        }
    }

    internal void Map(IEndpointRouteBuilder group, IConfiguration configuration, string name) {
        if (!Names.Contains(name, StringComparer.Ordinal))
            throw new InvalidOperationException(Undeclared(name, Names));

        lock (_mapped)
            if (!_mapped.Add(name))
                throw new InvalidOperationException(
                    $"MapElarionHttpApi maps the HTTP API '{name}' once; it was called twice for it.");

        _map(group, configuration, name);
    }

    internal static string Undeclared(string name, IReadOnlyList<string> declared) {
        return declared.Count == 0
            ? $"MapElarionHttpApi(\"{name}\") maps an HTTP API no handler declares: no [HttpEndpoint] handler or module "
              + "of the host has [HttpApi]."
            : $"MapElarionHttpApi(\"{name}\") maps an HTTP API no handler declares; the declared HTTP APIs are "
              + string.Join(", ", declared.Select(static api => $"'{api}'")) + ".";
    }
}
