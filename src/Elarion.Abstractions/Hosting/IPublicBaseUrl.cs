namespace Elarion.Abstractions.Hosting;

/// <summary>
/// The application's public base URL: the scheme, host, port and path base clients reach it at, such as
/// <c>https://example.com/suite</c> (ADR-0205). A module builds the absolute URL of one of its routes from it, in a
/// request and outside one alike, through <see cref="PublicBaseUrl.ToAbsoluteUrl"/>.
/// </summary>
/// <remarks>
/// <para>
/// Every host composed with <c>AddElarion</c> registers it as a scoped service. The default answers the configuration
/// value <c>PublicBaseUrl</c>; unset, it answers <see langword="null"/>, except that a web host in the Development
/// environment answers the current request's scheme, host and path base. Outside Development a request's <c>Host</c>
/// header never becomes the answer, so a link sent to someone else cannot point at a host its caller chose.
/// </para>
/// <para>
/// An application whose tenants each have a domain registers its own implementation, which maps the scope's tenant to
/// its domain; its registration takes precedence, and the framework's own absolute URLs follow it.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Operation]
/// public sealed class ListEndpoints(IPublicBaseUrl publicBaseUrl) : IHandler&lt;ListEndpointsRequest, Result&lt;Endpoints&gt;&gt; {
///     public ValueTask&lt;Result&lt;Endpoints&gt;&gt; HandleAsync(ListEndpointsRequest request, CancellationToken ct) =&gt;
///         ValueTask.FromResult(Result&lt;Endpoints&gt;.Success(
///             new Endpoints { OpenAiBaseUrl = publicBaseUrl.ToAbsoluteUrl("/ai-gateway/v1") }));   // https://example.com/suite/ai-gateway/v1
/// }
/// </code>
/// </example>
public interface IPublicBaseUrl {
    /// <summary>
    /// The public base URL for the current scope, or <see langword="null"/> when the host knows none here. An absolute
    /// <c>http</c> or <c>https</c> URL without user information, query or fragment; its path is the path base, without a
    /// trailing slash unless it is the root.
    /// </summary>
    Uri? Find();
}
