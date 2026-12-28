namespace Elarion.AspNetCore;

/// <summary>
/// Marks the endpoint of one operation on the operation wire (ADR-0161): its name, whether it is a query, and its
/// module. <c>MapElarionOperations</c> attaches it; the OpenAPI package reads it to write the operation name as the
/// <c>operationId</c>, and the schema export reads the route of the endpoints that carry it to learn the prefix the
/// operations are mapped at.
/// </summary>
public sealed class ElarionOperationEndpointMetadata {
    /// <summary>Creates the marker of one operation's endpoint.</summary>
    /// <param name="operation">The operation name, as in the URL.</param>
    /// <param name="isQuery">Whether the operation only reads (an <c>IQuery</c> request): served under <c>QUERY</c> and <c>POST</c>.</param>
    /// <param name="module">The module the operation belongs to; <see langword="null"/> for none.</param>
    public ElarionOperationEndpointMetadata(string operation, bool isQuery, string? module) {
        ArgumentException.ThrowIfNullOrEmpty(operation);
        Operation = operation;
        IsQuery = isQuery;
        Module = module;
    }

    /// <summary>
    /// The operation name, the last segment of the endpoint's route unless <see cref="FormerName"/> is set.
    /// </summary>
    public string Operation { get; }

    /// <summary>
    /// The former name in the route, for the endpoint that serves the operation under one
    /// (<see cref="Abstractions.OperationAttribute.Aliases"/>); otherwise <see langword="null"/>.
    /// </summary>
    public string? FormerName { get; init; }

    /// <summary>Whether the operation is a query, served under <c>QUERY</c> as well as <c>POST</c>.</summary>
    public bool IsQuery { get; }

    /// <summary>The module the operation belongs to, or <see langword="null"/>.</summary>
    public string? Module { get; }
}
