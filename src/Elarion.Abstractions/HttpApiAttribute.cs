namespace Elarion.Abstractions;

/// <summary>
/// Puts the <see cref="HttpEndpointAttribute"/> routes of a handler, or of every handler of a module, into the HTTP API
/// of <see cref="Name"/>: a named set of routes the host maps under a prefix of its own with
/// <c>app.MapElarionHttpApi(name, prefix)</c>, with its own conventions and its own OpenAPI document (ADR-0233).
/// <c>app.MapElarion()</c> does not map them.
/// </summary>
/// <remarks>
/// On a handler it wins over its module's. A handler belongs to at most one HTTP API; versions of an API are separate
/// HTTP APIs (<c>public-v1</c>, <c>public-v2</c>). A name is letters, digits, <c>-</c>, <c>_</c> and <c>.</c>.
/// </remarks>
/// <example>
/// <code>
/// [AppModule("Billing")]
/// [HttpApi("public")]
/// public static class BillingModule;
///
/// // In the host:
/// app.MapElarionHttpApi("public", "/api/v1").RequireAuthorization("api");
/// app.MapElarion();
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class HttpApiAttribute : Attribute {
    /// <summary>Puts the routes into the HTTP API of <paramref name="name"/>.</summary>
    /// <param name="name">The HTTP API's name.</param>
    public HttpApiAttribute(string name) {
        Name = name;
    }

    /// <summary>The HTTP API's name.</summary>
    public string Name { get; }
}
