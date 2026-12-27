namespace Elarion.Generators;

/// <summary>
/// Adds the permission an operation requires by default — its own name (ADR-0141) — to each operation's client
/// metadata. An inferred name is prefixed with its owning module only once the modules are known, so — like
/// <see cref="ErrorContractScopes"/> — this is a second stage over the discovered operations, combined with the shared
/// module provider and the current compilation; it resolves the name by the rule the handler registration generator
/// passes to the authorization decorator, so the exported requirement and the enforced one cannot disagree. It also
/// resolves the <c>ElarionPermissions</c> references of <c>AnyOf</c> permissions against the compilation's root
/// namespace, which a per-node discovery cannot see.
/// </summary>
internal static class ClientRequirementScopes {
    /// <summary>
    /// Returns <paramref name="models"/> with the operation's own permission added to every current-compilation
    /// operation that takes it, and with the catalog references of its <c>AnyOf</c> permissions resolved against
    /// <paramref name="rootNamespace"/>. A model decoded from a referenced manifest already carries both resolved.
    /// </summary>
    public static EquatableArray<RpcMethodEmission.Model> Apply(
        EquatableArray<RpcMethodEmission.Model> models,
        EquatableArray<ModuleScanner.Module> modules,
        Microsoft.CodeAnalysis.Compilation compilation,
        string rootNamespace,
        CancellationToken ct) {
        if (!models.Any(static model => model.Client is { MemberPermissions.IsEmpty: false } or
                { AnyOfPermissions.IsEmpty: false } or { TakesOperationPermission: true }))
            return models;

        var result = new List<RpcMethodEmission.Model>(models.Length);
        foreach (var model in models) {
            ct.ThrowIfCancellationRequested();
            if (model is not { HandlerMetadataName: not null, Client: { } client }) {
                result.Add(model);
                continue;
            }

            if (client.TakesOperationPermission) {
                var permissions = new SortedSet<string>(client.Permissions, StringComparer.Ordinal) {
                    OperationName(model, modules)
                };
                client = client with {
                    Permissions = permissions.ToEquatableArray(),
                    RequiresAuthentication = true,
                    TakesOperationPermission = false
                };
            }

            if (!client.AnyOfPermissions.IsEmpty)
                client = client with {
                    AnyOfPermissions = client.AnyOfPermissions
                        .Select(permissions => ResolveCatalog(permissions, rootNamespace))
                        .ToEquatableArray()
                };

            if (!client.MemberPermissions.IsEmpty)
                client = client with {
                    MemberPermissions = client.MemberPermissions
                        .Select(permission => permission with {
                            AnyOf = ResolveCatalog(permission.AnyOf, rootNamespace)
                        })
                        .ToEquatableArray()
                };

            result.Add(client == model.Client ? model : model with { Client = client });
        }

        return result.ToEquatableArray();
    }

    private static EquatableArray<string> ResolveCatalog(EquatableArray<string> expressions, string rootNamespace) {
        return expressions
            .Select(expression => MemberPermissionDiscovery.ResolveCatalog(expression, rootNamespace))
            .ToEquatableArray();
    }

    // The resolved name: an explicit one verbatim, an inferred one prefixed with its owning module.
    private static string OperationName(RpcMethodEmission.Model model, EquatableArray<ModuleScanner.Module> modules) {
        if (!model.IsNameInferred)
            return model.MethodName;

        var module = ModuleScanner.FindBest(model.HandlerNamespace, modules.AsImmutableArray);
        return module is null
            ? model.MethodName
            : $"{RpcMethodEmission.CamelCaseModule(module.Name)}.{model.MethodName}";
    }
}
