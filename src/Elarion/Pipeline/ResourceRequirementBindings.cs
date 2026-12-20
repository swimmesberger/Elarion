using Elarion.Abstractions.Authorization;

namespace Elarion.Pipeline;

/// <summary>
/// Resolves a handler's record rules (<c>[RequireResource]</c>) for one request from the generated
/// <see cref="ResourceRequirementBinding{TRequest}"/>s. Shared by the unary and the stream authorization decorators.
/// </summary>
internal static class ResourceRequirementBindings {
    /// <summary>The record rules of <paramref name="request"/>; empty without bindings.</summary>
    public static ResourceRequirement[] Resolve<TRequest>(
        IReadOnlyList<ResourceRequirementBinding<TRequest>>? bindings, TRequest request) {
        if (bindings is not { Count: > 0 }) return [];

        var resolved = new ResourceRequirement[bindings.Count];
        for (var i = 0; i < bindings.Count; i++) resolved[i] = bindings[i].Resolve(request);

        return resolved;
    }
}
