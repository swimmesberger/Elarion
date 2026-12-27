using Elarion.Abstractions;

namespace Elarion.JsonRpc;

/// <summary>
/// Maps the framework's transport-agnostic <see cref="AppError"/> / <see cref="ErrorKind"/> onto JSON-RPC 2.0
/// error codes and carries the stable <see cref="AppError.Code"/> and typed <see cref="AppError.Data"/> as
/// <c>error.data = { code, data? }</c> on every error. Protocol-level kinds reuse the spec codes (e.g. invalid params, internal error); the remaining
/// application kinds use the reserved JSON-RPC server range (-32000 to -32099).
/// </summary>
/// <remarks>
/// This is the framework's default mapping, used by <see cref="JsonRpcDispatcher"/> via
/// <see cref="JsonRpcAppErrorTranslator"/>. Applications needing different codes can register their own
/// <c>IAppErrorTranslator&lt;RpcError&gt;</c> to override it.
/// </remarks>
public static class AppErrorMapper {
    /// <summary>
    /// Converts an <see cref="AppError"/> to a JSON-RPC <see cref="RpcError"/>: the numeric code follows the kind and
    /// <c>error.data</c> is always <c>{ "code": ..., "data": &lt;payload&gt; }</c>, <c>data</c> omitted when there is no payload.
    /// </summary>
    public static RpcError ToRpcError(AppError error) {
        return new RpcError {
            Code = MapToCode(error.Kind),
            Message = error.Message,
            Data = new RpcErrorData { Code = error.Code, Data = error.Data }
        };
    }

    /// <summary>Maps an <see cref="ErrorKind"/> to its JSON-RPC integer error code.</summary>
    /// <remarks>
    /// The application-range codes (-32001..-32007) are a wire contract mirrored by the TypeScript client
    /// generator (<c>src/elarion-client-generator/src/rpc-client-source.ts</c>, <c>ElarionErrorCodes</c>
    /// and the <c>RpcError</c> getters). Keep both in sync — changing a code breaks every generated client.
    /// </remarks>
    public static int MapToCode(ErrorKind kind) {
        return kind switch {
            ErrorKind.Validation => -32602, // Invalid params
            ErrorKind.NotFound => -32001,
            ErrorKind.Conflict => -32002,
            ErrorKind.Forbidden => -32003,
            ErrorKind.BusinessRule => -32004,
            ErrorKind.Unauthorized => -32005,
            ErrorKind.DecisionRequired => -32006,
            ErrorKind.RateLimited => -32007,
            ErrorKind.Internal => -32603, // Internal error
            _ => -32603
        };
    }
}
