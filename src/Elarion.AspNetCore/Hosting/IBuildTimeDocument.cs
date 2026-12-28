namespace Elarion.AspNetCore;

/// <summary>
/// A document the host describes itself with, which the build-time export writes beside the schema (ADR-0236): the
/// export starts the host once, inert, and writes every registration it resolves from it. A package registers one per
/// document it describes; <c>Elarion.AspNetCore.OpenApi</c> registers one per OpenAPI document, so the export itself
/// refers to no package that makes one.
/// </summary>
public interface IBuildTimeDocument {
    /// <summary>
    /// The document's path below the export's documents directory, relative and with forward slashes, for example
    /// <c>openapi/v1.json</c>.
    /// </summary>
    string Path { get; }

    /// <summary>
    /// Whether it is the OpenAPI document of an HTTP API (<c>[HttpApi]</c>), at <c>openapi/{name}.json</c>. Others than the
    /// application's own client depend on such an API, so the build compares the document with the last release's (ADR-0315).
    /// </summary>
    bool IsHttpApi => false;

    /// <summary>Writes the document to <paramref name="destination"/>.</summary>
    /// <param name="services">The services of the started host.</param>
    /// <param name="destination">The stream the export writes to the document's file once every document succeeded.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task WriteAsync(IServiceProvider services, Stream destination, CancellationToken cancellationToken);
}
