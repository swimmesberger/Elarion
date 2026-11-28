namespace Elarion.Generators;

/// <summary>
/// Merges the authentication an <c>[ElarionAuthorizationDefaults]</c> requires into each operation's client
/// metadata. The default lives on the module class or the assembly, outside the handler, so — like
/// <see cref="ErrorContractScopes"/> — this is a second stage over the discovered operations, combined with the shared
/// module provider and the current compilation, and it resolves the default with the same code the handler
/// registration generator uses to attach the authorization decorator, so the exported requirement and the enforced
/// one cannot disagree. It also resolves the <c>ElarionPermissions</c> references of member-scoped permissions against
/// the compilation's root namespace, which a per-node discovery cannot see.
/// </summary>
internal static class ClientRequirementScopes {
    /// <summary>
    /// Returns <paramref name="models"/> with <c>RequiresAuthentication</c> set on every current-compilation operation
    /// a default in scope guards, and with the catalog references of its member-scoped permissions resolved against
    /// <paramref name="rootNamespace"/>. A model decoded from a referenced manifest already carries both resolved.
    /// </summary>
    public static EquatableArray<RpcMethodEmission.Model> Apply(
        EquatableArray<RpcMethodEmission.Model> models,
        EquatableArray<ModuleScanner.Module> modules,
        Microsoft.CodeAnalysis.Compilation compilation,
        string rootNamespace,
        CancellationToken ct) {
        var assemblyDefault = HandlerRegistrationGenerator.ResolveAssemblyAuthorizationDefault(compilation);
        var moduleDefaults = HandlerRegistrationGenerator.BuildModuleMaps(compilation, modules, ct).AuthDefaults;
        var hasDefaults = assemblyDefault || moduleDefaults.Count > 0;
        if (!hasDefaults && !models.Any(static model => model.Client is { MemberPermissions.IsEmpty: false }))
            return models;

        var result = new List<RpcMethodEmission.Model>(models.Length);
        foreach (var model in models) {
            ct.ThrowIfCancellationRequested();
            if (model is not { HandlerMetadataName: not null, Client: { } client }) {
                result.Add(model);
                continue;
            }

            if (hasDefaults && client is { AllowAnonymous: false, RequiresAuthentication: false }
                            && HandlerRegistrationGenerator.ResolveAuthorizationDefault(
                                model.HandlerNamespace, moduleDefaults, assemblyDefault))
                client = client with { RequiresAuthentication = true };

            if (!client.MemberPermissions.IsEmpty)
                client = client with {
                    MemberPermissions = client.MemberPermissions
                        .Select(permission => permission with {
                            AnyOf = permission.AnyOf
                                .Select(expression => MemberPermissionDiscovery.ResolveCatalog(expression, rootNamespace))
                                .ToEquatableArray()
                        })
                        .ToEquatableArray()
                };

            result.Add(client == model.Client ? model : model with { Client = client });
        }

        return result.ToEquatableArray();
    }
}
