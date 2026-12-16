namespace Elarion.Abstractions;

/// <summary>
/// Declares how large a request the handler takes, on the handler, where its transports read it: the generated
/// <c>[HttpEndpoint]</c> mapping and the operation wire refuse a larger body with <c>413</c> before the handler runs.
/// </summary>
/// <remarks>
/// <para>
/// The limit counts the bytes of the request body as they arrive, the whole form with its files or the whole JSON. It
/// holds in both directions: a body over it is refused although the server would take it, and a body under it is read
/// although the server's default is lower (30 MB on Kestrel, 128 MB for a multipart form), unless the host gave the
/// endpoint a size limit of its own. The answer is a problem details body with <see cref="ErrorCodes.RequestTooLarge"/>
/// and the limit as <see cref="RequestTooLargeData"/>, which is also in the handler's error contract without declaring
/// it. A caller the handler would refuse learns that first.
/// </para>
/// <para>
/// MCP and connections carry messages, not request bodies; their own limits apply there and this one does not. For a
/// file the client uploads before the call, declare <see cref="UploadLimitsAttribute"/> on the request member instead.
/// A proxy in front of the host has a limit of its own.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [HttpEndpoint(HttpVerb.Post, "statements")]
/// [RequestLimits(MaxBytes = 50L * 1024 * 1024)]
/// public sealed class ImportStatement : IHandler&lt;ImportStatement.Command, Result&lt;ImportStatement.Response&gt;&gt; { … }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = false)]
public sealed class RequestLimitsAttribute : Attribute {
    /// <summary>
    /// The largest accepted request body in bytes. Required: a missing, zero or negative value is a build error
    /// (<c>ELHTTP010</c>).
    /// </summary>
    public long MaxBytes { get; set; }
}

/// <summary>
/// The payload of <see cref="ErrorCodes.RequestTooLarge"/>: the limit the request broke, so a client words the answer in
/// its own language and unit.
/// </summary>
public sealed record RequestTooLargeData {
    /// <summary>The largest accepted request body in bytes.</summary>
    public required long MaxBytes { get; init; }
}
