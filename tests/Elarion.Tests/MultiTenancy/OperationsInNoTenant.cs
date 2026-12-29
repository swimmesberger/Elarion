using System.Reflection;
using System.Runtime.CompilerServices;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.MultiTenancy;

/// <summary>
/// The operations of a module's package, each called by a caller in no tenant (ADR-0326). It takes them from the package, so a new
/// operation that forgets to ask for the permission for all tenants fails the test of its module.
/// </summary>
internal static class OperationsInNoTenant {
    /// <summary>The names of the operations in the package of <paramref name="module"/>, sorted.</summary>
    public static string[] Of(Type module) {
        return [.. Handlers(module).Select(static handler => handler.Operation).Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The names of the operations that refuse the caller of <paramref name="scope"/> as forbidden, with <paramref name="code"/>, sorted.
    /// Each handler is called with an empty request, since the tenant is decided before anything in it is read.
    /// </summary>
    public static async Task<string[]> RefusedAsync(IServiceProvider scope, Type module, string code, CancellationToken ct) {
        var call = typeof(OperationsInNoTenant).GetMethod(nameof(CallAsync), BindingFlags.NonPublic | BindingFlags.Static)!;
        var refused = new List<string>();
        foreach (var (operation, type) in Handlers(module)) {
            var contract = type.GetInterfaces().Single(static i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IHandler<,>));
            object[] audit = type.GetConstructors().Single().GetParameters().Any(static p => p.ParameterType == typeof(IAuditScope))
                ? [new NoAudit()]
                : [];
            var handler = ActivatorUtilities.CreateInstance(scope, type, audit);
            var types = contract.GetGenericArguments();
            var error = await (Task<AppError?>)call.MakeGenericMethod(types[0], types[1].GetGenericArguments().Single())
                .Invoke(null, [handler, ct])!;
            if (error is { Kind: ErrorKind.Forbidden } && error.Code == code) refused.Add(operation);
        }

        return [.. refused.Order(StringComparer.Ordinal)];
    }

    private static IEnumerable<(string Operation, Type Handler)> Handlers(Type module) {
        return module.Assembly.GetTypes()
            .Select(static type => (type.GetCustomAttribute<OperationAttribute>()?.Name, type))
            .Where(static found => found.Name is not null)
            .Select(static found => (found.Name!, found.type));
    }

    private static async Task<AppError?> CallAsync<TRequest, TValue>(object handler, CancellationToken ct) {
        var request = (TRequest)RuntimeHelpers.GetUninitializedObject(typeof(TRequest));
        try {
            var result = await ((IHandler<TRequest, Result<TValue>>)handler).HandleAsync(request, ct);
            return result.IsSuccess ? null : result.Error;
        }
        catch (Exception failure) when (failure is not OperationCanceledException) {
            // It went on with the empty request, so it did not ask: the test names the operation.
            return null;
        }
    }
}

/// <summary>A caller who holds every permission, also that for all tenants.</summary>
internal sealed class HoldsEverything : IPermissionChecker {
    public bool Holds(string permission) {
        return true;
    }
}

/// <summary>The audit scope of a handler that is called without its pipeline.</summary>
internal sealed class NoAudit : IAuditScope {
    public bool IsActive => false;

    public void SetResource(string type, string id, string? parentType = null, string? parentId = null) {
    }

    public void SetResourceId(string id) {
    }

    public void AddChange(AuditChange change) {
    }

    public void AddDetail(string name, string value) {
    }
}
