using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;

namespace Elarion.Tests.Connections;

// The operation the allocation gate of the low-allocation dispatch profile (ADR-0066) dispatches over a connection, with
// the registrations the build writes for it: a singleton handler without the observability decorator, and its way in.

/// <summary>The module of the operation the allocation gate dispatches.</summary>
[AppModule("LowAllocationTests")]
public static partial class LowAllocationTestsModule;

/// <summary>
/// An operation in the full low-allocation profile: a singleton without telemetry, which admits every caller (a
/// singleton cannot take an operation permission, whose authorizer is scoped).
/// </summary>
[Operation("lowAllocation.echo", Transports = OperationTransports.None)]
[AllowAnonymous]
[HandlerScope(ServiceScope.Singleton)]
[HandlerTelemetry(HandlerTelemetryMode.None)]
public sealed class LowAllocationEcho : IHandler<LowAllocationEcho.Query, Result<int>> {
    /// <summary>The value to answer one more than.</summary>
    public sealed record Query(int Value) : IQuery<Query, int>;

    /// <inheritdoc />
    public ValueTask<Result<int>> HandleAsync(Query request, CancellationToken ct) {
        Result<int> result = request.Value + 1;
        return new ValueTask<Result<int>>(result);
    }
}
