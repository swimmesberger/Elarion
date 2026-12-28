namespace Elarion.Abstractions.Dispatch;

/// <summary>
/// What a client needs to call an <c>[HttpEndpoint]</c> handler that is not an operation on the operation wire: its
/// name, its route, its request and answer, where each request member travels, and the declarations a client may know
/// before calling. The generated mapping attaches it to the route as endpoint metadata, and the schema export writes it
/// into the schema's <c>endpoints</c> block, from which the TypeScript client is generated (ADR-0219).
/// </summary>
/// <remarks>
/// It describes a route; it registers nothing. A handler with this contract is in no <see cref="OperationDispatcher"/>, so
/// the operation wire, MCP and connections cannot call it.
/// </remarks>
public sealed record HttpEndpointContract {
    /// <summary>
    /// The name of the endpoint in the generated client, <c>{module}.{handler}</c>: the operation name the handler would
    /// have with <c>[Operation]</c>, which is also the permission it requires by default (ADR-0141).
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// The former names of the operation (<see cref="OperationAttribute.Aliases"/>). Its route has none: they tell a check
    /// of released contracts that an endpoint of another name is this one.
    /// </summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>The HTTP method.</summary>
    public required HttpVerb Verb { get; init; }

    /// <summary>
    /// The route the endpoint is served at. The generated metadata carries the handler's own template; a reader of mapped
    /// endpoints replaces it with the whole path, the prefix of the module's and the host's groups included, with
    /// parameters written <c>{name}</c>, <c>{name?}</c> (optional) and <c>{*name}</c> (the rest of the path).
    /// </summary>
    public required string Route { get; init; }

    /// <summary>
    /// The HTTP API the route belongs to (<c>[HttpApi]</c>, ADR-0233), or <see langword="null"/> for a route of the
    /// application's own client. A reader of mapped endpoints fills it in.
    /// </summary>
    public string? HttpApi { get; init; }

    /// <summary>
    /// Whether the handler is an operation of the operation wire as well. The generated client calls that; the contract is on
    /// the route because outsiders call it, which counts for what the operation may ask of its callers.
    /// </summary>
    public bool OnOperationWire { get; init; }

    /// <summary>The request type.</summary>
    public required Type RequestType { get; init; }

    /// <summary>
    /// The type of the JSON answer; <see langword="null"/> when a success has no body (<c>204</c>) or is a file. For a
    /// created resource it is the type inside the envelope, which is what travels.
    /// </summary>
    public Type? ResponseType { get; init; }

    /// <summary>Whether a success is a file: the body is its bytes, with its content type and name in the headers.</summary>
    public bool AnswersFile { get; init; }

    /// <summary>
    /// Whether the whole request is the JSON body. Otherwise <see cref="Members"/> says where each member travels.
    /// </summary>
    public bool RequestIsBody { get; init; }

    /// <summary>The request's members by where they travel; empty when <see cref="RequestIsBody"/> is set.</summary>
    public IReadOnlyList<HttpEndpointMember> Members { get; init; } = [];

    /// <summary>Whether the handler is <c>[Idempotent]</c>: a call carries an <c>Idempotency-Key</c> header.</summary>
    public bool Idempotent { get; init; }

    /// <summary>The largest request body in bytes (<see cref="RequestLimitsAttribute"/>); <see langword="null"/> when undeclared.</summary>
    public long? MaxRequestBytes { get; init; }

    /// <summary>The errors the handler declares (ADR-0080).</summary>
    public IReadOnlyList<ErrorContract> Errors { get; init; } = [];

    /// <summary>The module, the requirements and the hints of the handler, as for an operation (ADR-0085).</summary>
    public OperationClientMetadata? Client { get; init; }
}

/// <summary>One request member of an <see cref="HttpEndpointContract"/> and where its value travels.</summary>
public sealed record HttpEndpointMember {
    /// <summary>The CLR name of the request member.</summary>
    public required string Member { get; init; }

    /// <summary>Where the value travels.</summary>
    public required HttpMemberSource Source { get; init; }

    /// <summary>The name it travels under: the route parameter, query key, header or form field.</summary>
    public required string Name { get; init; }
}

/// <summary>Where a request member of an HTTP endpoint travels.</summary>
public enum HttpMemberSource {
    /// <summary>A parameter of the route.</summary>
    Route,

    /// <summary>The query string; a list repeats the key.</summary>
    Query,

    /// <summary>A request header.</summary>
    Header,

    /// <summary>A form field, or a file of a multipart form.</summary>
    Form,

    /// <summary>The JSON body, which is this one member's value.</summary>
    Body
}
