using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;

namespace Elarion.Pipeline;

/// <summary>
/// Answers the response members marked <see cref="VisibleWithAttribute"/> as <see langword="null"/> for a caller who
/// does not hold their permission. The generator attaches it, just inside the authorization gate, to every handler
/// whose response reaches such a member, and supplies the reflection-free copy function it emits for the response
/// type.
/// </summary>
/// <remarks>
/// <para>
/// It sits outside caching, idempotency and the transaction, so a cached or replayed answer is stored whole and hidden
/// per caller. A caller holding every permission the response uses gets the handler's value unchanged; anyone else
/// gets a copy. A failure whose payload is the response type (a preview that changed carries the new outcome) is
/// hidden the same way.
/// </para>
/// <para>
/// The decision is <see cref="IPermissionChecker"/>'s. A host without one registered hides every marked member, so a
/// missing registration never discloses a member.
/// </para>
/// </remarks>
/// <typeparam name="TRequest">The request type.</typeparam>
/// <typeparam name="TResponse">
/// The handler's result: <see cref="Result{T}"/>, or a result with declared errors, which this stage carries as it is
/// (ADR-0210).
/// </typeparam>
/// <typeparam name="TValue">The success value of the handler's result.</typeparam>
public sealed class VisibilityDecorator<TRequest, TResponse, TValue> : IHandler<TRequest, TResponse>
    where TResponse : IValueResult<TResponse, TValue> {
    private readonly IHandler<TRequest, TResponse> _inner;
    private readonly IPermissionChecker _permissions;
    private readonly string[] _usedPermissions;
    private readonly Func<TValue, IPermissionChecker, TValue> _hide;

    /// <summary>Creates the decorator. Called by generated pipeline code.</summary>
    /// <param name="inner">The rest of the pipeline.</param>
    /// <param name="permissions">The permission decision, or <see langword="null"/> to hide every marked member.</param>
    /// <param name="usedPermissions">Every permission a <see cref="VisibleWithAttribute"/> in the response names.</param>
    /// <param name="hide">The generated function that copies a value with the members the caller may not see hidden.</param>
    public VisibilityDecorator(
        IHandler<TRequest, TResponse> inner,
        IPermissionChecker? permissions,
        string[] usedPermissions,
        Func<TValue, IPermissionChecker, TValue> hide) {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(usedPermissions);
        ArgumentNullException.ThrowIfNull(hide);
        _inner = inner;
        _permissions = permissions ?? NoPermissions.Instance;
        _usedPermissions = usedPermissions;
        _hide = hide;
    }

    /// <inheritdoc />
    public async ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken ct) {
        var result = await _inner.HandleAsync(request, ct).ConfigureAwait(false);
        if (HoldsEveryUsedPermission())
            return result;

        if (result.IsSuccess)
            return TResponse.Success(_hide(result.Value, _permissions));

        // Read once: a result with declared errors describes a declared error anew on every read.
        var error = result.Error;
        return error.Data is TValue data
            ? TResponse.Failure(error with { Data = _hide(data, _permissions) })
            : result;
    }

    private bool HoldsEveryUsedPermission() {
        foreach (var permission in _usedPermissions)
            if (!_permissions.Holds(permission))
                return false;

        return true;
    }
}

/// <summary>The decision of a host without an <see cref="IPermissionChecker"/>: nothing is held (fail closed).</summary>
internal sealed class NoPermissions : IPermissionChecker {
    public static readonly NoPermissions Instance = new();

    public bool Holds(string permission) {
        return false;
    }
}
