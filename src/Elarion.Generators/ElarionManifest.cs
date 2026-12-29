using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

internal static class ElarionManifest {
    public const string SchemaKey = "Elarion.Manifest.Schema";
    public const string SchemaVersion = "2";

    /// <summary>
    /// A referenced assembly advertises an Elarion manifest whose schema version this generator does not
    /// understand. Its entries (modules, HTTP/RPC endpoints, permission-catalog entries) are skipped rather than
    /// misparsed — reported loudly because dropping permission/role entries silently would weaken authorization.
    /// </summary>
    public static readonly DiagnosticDescriptor UnsupportedManifestSchema = new(
        "ELMOD003",
        "Unsupported Elarion manifest schema version",
        "Referenced assembly '{0}' advertises Elarion manifest schema version '{1}', but this generator "
        + "understands version '{2}'; its manifest entries (modules, endpoints, permissions) are skipped. "
        + "Rebuild the reference against a matching Elarion version.",
        "Elarion.Modules",
        DiagnosticSeverity.Warning,
        true);

    /// <summary>
    /// An <c>[AppModule(OptIn = true)]</c> that cannot be opt-in (ADR-0317): the manifest generator reports one with a
    /// schema, the bootstrapper one in the application's own assembly.
    /// </summary>
    public static readonly DiagnosticDescriptor InvalidOptIn = new(
        "ELMOD037",
        "A module cannot be opt-in",
        "Module '{0}' is declared OptIn, but it {1}",
        "Elarion.Modules",
        DiagnosticSeverity.Error,
        true);

    // v2 replaces the declared DependsOn and the module kind with the derived dependencies (ADR-0140); v3 drops the
    // GetJsonTypeInfoResolver hook flag, because a module's JSON contexts are discovered and registered by its own
    // generated services class (ADR-0149).
    public const string ModuleKey = "Elarion.Manifest.Module.v3";
    public const string ModulePartKey = "Elarion.Manifest.ModulePart.v1";
    public const string ModuleEndpointsKey = "Elarion.Manifest.ModuleEndpoints.v1";
    // v2 appends the compile-time binding-member classification (ADR-0071); v1 entries predate generator-owned
    // binding and cannot be mapped safely, so they are not decoded — rebuild the module assembly to re-publish.
    // The CustomizeEndpoint hook type rides a count-gated appended field (no key bump): a 12-field entry
    // predates the hook and decodes with none.
    public const string HttpEndpointKey = "Elarion.Manifest.HttpEndpoint.v2";
    // v2 appends the Connection transport flag and the declared error contract (ADR-0080).
    public const string RpcMethodKey = "Elarion.Manifest.RpcMethod.v2";
    public const string ResourceFilterKey = "Elarion.Manifest.ResourceFilter.v1";
    public const string PermissionKey = "Elarion.Manifest.Permission.v1";
    public const string RoleKey = "Elarion.Manifest.Role.v1";
    public const string PermissionSetKey = "Elarion.Manifest.PermissionSet.v1";
    public const string VariantKey = "Elarion.Manifest.Variant.v1";
    public const string SettingContainerKey = "Elarion.Manifest.SettingContainer.v1";

    // A [SettingDefinitions] container, carried so the host-side ElarionSettingDefinitions static aggregates
    // setting definitions across referenced assemblies (a container that is not public cannot be referenced from
    // another assembly, so it contributes nothing there). ADR-0078.
    public sealed record SettingContainer(string ContainerFqn, bool IsPublic);
    public const string FeatureFlagKey = "Elarion.Manifest.FeatureFlag.v1";

    // A [RequirePermission(resource, verb)]/[RequireRole] declared by a handler, or the permission an operation
    // requires by default (its name, ADR-0141), carried so the host-side ElarionPermissions static can aggregate the
    // permission catalog across referenced module assemblies. Namespace is the declaring handler's namespace (the
    // static resolves the owning module by longest prefix); Kind the operation's kind when it is a handler's (an
    // optional fourth field, so a manifest without it stays readable). A dotless operation name has Resource "".
    public sealed record Permission(string Namespace, string Resource, string Verb, OperationDefaults.Kind? Kind = null);

    public sealed record Role(string Namespace, string Value);

    // A [PermissionSet] of a module (ADR-0217), carried so the host-side ElarionPermissionSets static lists the sets of
    // referenced module assemblies.
    public sealed record PermissionSet(
        string ModuleName, string Name, string Label, string? Description, EquatableArray<string> Permissions);

    // A [FeatureVariant]/[ConfigurationVariant] implementation's contribution to the variant registry (one per
    // contract), carried so the host-side ElarionVariants static aggregates switches across referenced
    // assemblies. Namespace is the implementation's namespace (the static resolves the owning module — or
    // "platform" for none — by longest prefix); ContractIsPublic gates the aggregating assembly's typeof()
    // emission (an internal contract still contributes its key/values, but no Type).
    public sealed record Variant(
        string Namespace,
        bool IsConfiguration,
        string SelectorKey,
        string ContractFqn,
        string? Value,
        bool IsDefault,
        bool ContractIsPublic
    );

    // A declared feature flag ([FeatureFlag] on a resolver class, or [BackendFeatureFlag]), carried so every
    // assembly that gates on or aggregates flags sees the declarations of its references: the host-side
    // "used but undeclared" and "declared twice" checks (ELFLAG001/ELFLAG002) and the ElarionFeatureFlags
    // registry resolve against the union of this assembly's declarations and these. Namespace is the declaring
    // type's namespace (the consumer resolves the owning module by longest prefix); IsCode distinguishes a
    // code-defined flag (resolver class) from a backend-evaluated one.
    public sealed record FeatureFlag(
        string Namespace,
        string Name,
        string? Description,
        bool ExposeToClient,
        bool IsCode
    );

    // A generated [ResourceFilter] data-level authorizer that the host bootstrapper registers as
    // IQueryAuthorizer<TEntity>. The emitted-member contract: a non-shared spec exposes a static
    // `Specification` singleton (registered AddSingleton); a shared spec is a scoped service with a
    // grant-source constructor (registered AddScoped). See ADR-0014. A spec or entity that is not public cannot be
    // named by another assembly's bootstrapper, so its own assembly emits a public registrar (RegistrarFqn, with a
    // static Register(IServiceCollection)) and the bootstrapper calls that instead.
    public sealed record ResourceFilter(
        string SpecFqn,
        string EntityFqn,
        string Namespace,
        bool IsShared,
        string? RegistrarFqn = null,
        // A filter over a [SqlRecord]: registered as its record's point check, not as an IQueryAuthorizer
        // (ADR-0287).
        bool IsSql = false
    );

    // An [AppModule] of the assembly. DependsOn holds the modules its types inject a type of (ADR-0140), derived by
    // ModuleDependencyDiscovery, sorted; the host bootstrapper orders the modules by it and checks it at start.
    // Schema is the module's declared schema, which gives it a migration stream of its own (ADR-0143), Database the
    // ElarionDatabaseKind member it names and DatabaseParts the part it declares per database (ADR-0209), OptIn whether a
    // host has to name it (ADR-0317); they are the last fields, and an entry without them decodes with none.
    public sealed record Module(
        string ModuleName,
        string Namespace,
        string TypeFqn,
        EquatableArray<string> DependsOn,
        bool HasConfigureServices,
        bool HasMapEndpoints,
        bool HasConfigureEndpointGroup,
        string? Schema = null,
        string? Database = null,
        EquatableArray<DatabasePart> DatabaseParts = default,
        string? HttpApi = null,
        bool OptIn = false
    );

    // A module's part for one database ([ModuleDatabasePart], ADR-0209): the ElarionDatabaseKind member and the part's
    // assembly name. PublicKey is the part's public key for the InternalsVisibleTo the module's assembly grants it; it
    // stays in that assembly and is not published.
    public sealed record DatabasePart(string Database, string Assembly, string? PublicKey = null);

    // The assembly is a part of a module ([assembly: ModulePart], ADR-0140): every entry of its manifest belongs to
    // ModuleName. RegistrarFqn is the generated sibling whose ConfigureDefaultServices(IServiceCollection) the host
    // bootstrapper calls inside the module's switch; DependsOn holds the modules the part's types inject.
    public sealed record ModulePart(
        string ModuleName,
        string RegistrarFqn,
        EquatableArray<string> DependsOn
    );

    // A [ModuleEndpoints("Name")] static class contributing endpoint hooks to a module from another assembly
    // (typically a host or web companion assembly beside a web-free module assembly). The host bootstrapper
    // calls its MapEndpoints/ConfigureEndpointGroup hooks inside the named module's feature gate.
    public sealed record ModuleEndpoints(
        string ModuleName,
        string TypeFqn,
        bool HasMapEndpoints,
        bool HasConfigureEndpointGroup
    );

    public sealed record Data(
        IReadOnlyList<Module> Modules,
        IReadOnlyList<ModuleEndpoints> ModuleEndpointHooks,
        IReadOnlyList<HttpEndpointEmission.Model> HttpEndpoints,
        IReadOnlyList<RpcMethodEmission.Model> RpcMethods,
        IReadOnlyList<ResourceFilter> ResourceFilters,
        IReadOnlyList<Permission> Permissions,
        IReadOnlyList<Role> Roles,
        IReadOnlyList<Variant> Variants,
        IReadOnlyList<SettingContainer> SettingContainers,
        IReadOnlyList<FeatureFlag> FeatureFlags,
        IReadOnlyList<ModulePart> ModuleParts,
        IReadOnlyList<PermissionSet> PermissionSets
    ) {
        public static readonly Data Empty = new([], [], [], [], [], [], [], [], [], [], [], []);

        public bool HasEntries =>
            Modules.Count > 0 || ModuleEndpointHooks.Count > 0 || HttpEndpoints.Count > 0 || RpcMethods.Count > 0
            || ResourceFilters.Count > 0 || Permissions.Count > 0 || Roles.Count > 0 || Variants.Count > 0
            || SettingContainers.Count > 0
            || FeatureFlags.Count > 0 || ModuleParts.Count > 0 || PermissionSets.Count > 0;

        /// <summary>
        /// The module an entry of this one assembly's manifest belongs to (ADR-0140): the module the assembly is a part
        /// of, or the module of this manifest whose namespace contains <paramref name="ns"/>. Namespaces never match
        /// across assemblies, so call this on one reference's data, before <see cref="Combine"/>.
        /// </summary>
        public string? OwnerOf(string ns) {
            if (ModuleParts.Count > 0)
                return ModuleParts[0].ModuleName;

            Module? best = null;
            foreach (var module in Modules)
                if (ModuleScanner.IsInScope(ns, module.Namespace) &&
                    (best is null || module.Namespace.Length > best.Namespace.Length))
                    best = module;

            return best?.ModuleName;
        }

        /// <summary>
        /// This one assembly's manifest without <paramref name="modules"/> (ADR-0317): without the modules themselves, the
        /// entries that belong to them, the assembly's part in one of them and its endpoint hooks for one. Setting
        /// definitions belong to the assembly and stay.
        /// </summary>
        public Data Without(ISet<string> modules) {
            bool Belongs(string ns) {
                return OwnerOf(ns) is { } owner && modules.Contains(owner);
            }

            if (!Modules.Any(module => modules.Contains(module.ModuleName))
                && !ModuleParts.Any(part => modules.Contains(part.ModuleName))
                && !ModuleEndpointHooks.Any(hooks => modules.Contains(hooks.ModuleName)))
                return this;

            return new Data(
                Modules.Where(module => !modules.Contains(module.ModuleName)).ToList(),
                ModuleEndpointHooks.Where(hooks => !modules.Contains(hooks.ModuleName)).ToList(),
                HttpEndpoints.Where(endpoint => !Belongs(endpoint.HandlerNamespace)).ToList(),
                RpcMethods.Where(method => !Belongs(method.HandlerNamespace)).ToList(),
                ResourceFilters.Where(filter => !Belongs(filter.Namespace)).ToList(),
                Permissions.Where(permission => !Belongs(permission.Namespace)).ToList(),
                Roles.Where(role => !Belongs(role.Namespace)).ToList(),
                Variants.Where(variant => !Belongs(variant.Namespace)).ToList(),
                SettingContainers,
                FeatureFlags.Where(flag => !Belongs(flag.Namespace)).ToList(),
                ModuleParts.Where(part => !modules.Contains(part.ModuleName)).ToList(),
                PermissionSets.Where(set => !modules.Contains(set.ModuleName)).ToList());
        }

        public static Data Combine(IEnumerable<Data> manifests) {
            var moduleParts = new List<ModulePart>();
            var modules = new List<Module>();
            var moduleEndpointHooks = new List<ModuleEndpoints>();
            var httpEndpoints = new List<HttpEndpointEmission.Model>();
            var rpcMethods = new List<RpcMethodEmission.Model>();
            var resourceFilters = new List<ResourceFilter>();
            var permissions = new List<Permission>();
            var roles = new List<Role>();
            var variants = new List<Variant>();
            var settingContainers = new List<SettingContainer>();
            var featureFlags = new List<FeatureFlag>();
            var permissionSets = new List<PermissionSet>();

            foreach (var manifest in manifests) {
                moduleParts.AddRange(manifest.ModuleParts);
                modules.AddRange(manifest.Modules);
                moduleEndpointHooks.AddRange(manifest.ModuleEndpointHooks);
                httpEndpoints.AddRange(manifest.HttpEndpoints);
                rpcMethods.AddRange(manifest.RpcMethods);
                resourceFilters.AddRange(manifest.ResourceFilters);
                permissions.AddRange(manifest.Permissions);
                roles.AddRange(manifest.Roles);
                variants.AddRange(manifest.Variants);
                settingContainers.AddRange(manifest.SettingContainers);
                featureFlags.AddRange(manifest.FeatureFlags);
                permissionSets.AddRange(manifest.PermissionSets);
            }

            permissionSets.Sort(static (a, b) => {
                var byModule = string.Compare(a.ModuleName, b.ModuleName, StringComparison.Ordinal);
                return byModule != 0 ? byModule : string.Compare(a.Name, b.Name, StringComparison.Ordinal);
            });

            modules.Sort(static (a, b) => {
                var byName = string.Compare(a.ModuleName, b.ModuleName, StringComparison.Ordinal);
                if (byName != 0)
                    return byName;

                return string.Compare(a.TypeFqn, b.TypeFqn, StringComparison.Ordinal);
            });

            moduleEndpointHooks.Sort(static (a, b) => {
                var byName = string.Compare(a.ModuleName, b.ModuleName, StringComparison.Ordinal);
                if (byName != 0)
                    return byName;

                return string.Compare(a.TypeFqn, b.TypeFqn, StringComparison.Ordinal);
            });

            httpEndpoints.Sort(static (a, b) => {
                var byVerb = string.Compare(a.Verb, b.Verb, StringComparison.Ordinal);
                if (byVerb != 0)
                    return byVerb;
                var byRoute = string.Compare(a.Route, b.Route, StringComparison.Ordinal);
                if (byRoute != 0)
                    return byRoute;
                return string.Compare(a.EndpointName, b.EndpointName, StringComparison.Ordinal);
            });

            rpcMethods.Sort(static (a, b) => {
                var byMethod = string.Compare(a.MethodName, b.MethodName, StringComparison.Ordinal);
                if (byMethod != 0)
                    return byMethod;
                return string.Compare(a.RequestTypeFqn, b.RequestTypeFqn, StringComparison.Ordinal);
            });

            resourceFilters.Sort(static (a, b) => string.Compare(a.SpecFqn, b.SpecFqn, StringComparison.Ordinal));

            permissions.Sort(static (a, b) => {
                var byResource = string.Compare(a.Resource, b.Resource, StringComparison.Ordinal);
                if (byResource != 0)
                    return byResource;
                var byVerb = string.Compare(a.Verb, b.Verb, StringComparison.Ordinal);
                if (byVerb != 0)
                    return byVerb;
                var byNamespace = string.Compare(a.Namespace, b.Namespace, StringComparison.Ordinal);
                return byNamespace != 0 ? byNamespace : Nullable.Compare(a.Kind, b.Kind);
            });

            roles.Sort(static (a, b) => {
                var byValue = string.Compare(a.Value, b.Value, StringComparison.Ordinal);
                return byValue != 0 ? byValue : string.Compare(a.Namespace, b.Namespace, StringComparison.Ordinal);
            });

            variants.Sort(static (a, b) => {
                var byKey = string.Compare(a.SelectorKey, b.SelectorKey, StringComparison.Ordinal);
                if (byKey != 0)
                    return byKey;
                var byContract = string.Compare(a.ContractFqn, b.ContractFqn, StringComparison.Ordinal);
                if (byContract != 0)
                    return byContract;
                return string.Compare(a.Value, b.Value, StringComparison.Ordinal);
            });

            settingContainers.Sort(static (a, b) =>
                string.Compare(a.ContainerFqn, b.ContainerFqn, StringComparison.Ordinal));

            featureFlags.Sort(static (a, b) => {
                var byName = string.Compare(a.Name, b.Name, StringComparison.Ordinal);
                return byName != 0 ? byName : string.Compare(a.Namespace, b.Namespace, StringComparison.Ordinal);
            });

            moduleParts.Sort(static (a, b) => {
                var byName = string.Compare(a.ModuleName, b.ModuleName, StringComparison.Ordinal);
                return byName != 0 ? byName : string.Compare(a.RegistrarFqn, b.RegistrarFqn, StringComparison.Ordinal);
            });

            return new Data(
                modules, moduleEndpointHooks, httpEndpoints, rpcMethods, resourceFilters, permissions, roles,
                variants, settingContainers, featureFlags, moduleParts, permissionSets);
        }
    }

    public static string EncodeModule(Module module) {
        string?[] fields = [
            module.ModuleName,
            module.Namespace,
            module.TypeFqn,
            EncodeNames(module.DependsOn),
            EncodeBool(module.HasConfigureServices),
            EncodeBool(module.HasMapEndpoints),
            EncodeBool(module.HasConfigureEndpointGroup),
            module.Schema
        ];
        // A module that declares an HTTP API (ADR-0233), or is opt-in (ADR-0317), writes every field up to that one, the
        // empty ones as null.
        if (module.HttpApi is not null || module.OptIn) {
            string?[] all = [
                .. fields, module.Database,
                module.DatabaseParts.IsEmpty ? null : EncodeDatabaseParts(module.DatabaseParts), module.HttpApi
            ];
            return ElarionManifestCodec.EncodeFields(module.OptIn ? [.. all, EncodeBool(true)] : all);
        }

        // A module that names no database and declares no part for one keeps the eight fields it had before.
        if (!module.DatabaseParts.IsEmpty)
            return ElarionManifestCodec.EncodeFields([.. fields, module.Database, EncodeDatabaseParts(module.DatabaseParts)]);

        return module.Database is null
            ? ElarionManifestCodec.EncodeFields(fields)
            : ElarionManifestCodec.EncodeFields([.. fields, module.Database]);
    }

    // The parts, each a nested list of its database and assembly name.
    private static string EncodeDatabaseParts(EquatableArray<DatabasePart> parts) {
        return ElarionManifestCodec.EncodeFields(parts
            .Select(static part => (string?)ElarionManifestCodec.EncodeFields(part.Database, part.Assembly))
            .ToArray());
    }

    private static bool TryDecodeDatabaseParts(string? value, out EquatableArray<DatabasePart> parts) {
        parts = EquatableArray<DatabasePart>.Empty;
        if (value is null || !ElarionManifestCodec.TryDecodeFields(value, out var fields))
            return false;

        var result = new List<DatabasePart>(fields.Count);
        foreach (var field in fields) {
            if (field is null || !ElarionManifestCodec.TryDecodeFields(field, out var pair) || pair.Count != 2
                || pair[0] is null || pair[1] is null)
                return false;

            result.Add(new DatabasePart(pair[0]!, pair[1]!));
        }

        parts = result.ToEquatableArray();
        return true;
    }

    public static string EncodeModuleEndpoints(ModuleEndpoints hooks) {
        return ElarionManifestCodec.EncodeFields(
            hooks.ModuleName,
            hooks.TypeFqn,
            EncodeBool(hooks.HasMapEndpoints),
            EncodeBool(hooks.HasConfigureEndpointGroup));
    }

    public static bool TryDecodeModuleEndpoints(string value, out ModuleEndpoints? hooks) {
        hooks = null;
        if (!ElarionManifestCodec.TryDecodeFields(value, out var fields) || fields.Count != 4)
            return false;
        if (fields[0] is null || fields[1] is null)
            return false;
        if (!TryDecodeBool(fields[2], out var hasMapEndpoints) ||
            !TryDecodeBool(fields[3], out var hasConfigureEndpointGroup))
            return false;

        hooks = new ModuleEndpoints(fields[0]!, fields[1]!, hasMapEndpoints, hasConfigureEndpointGroup);
        return true;
    }

    public static string EncodeHttpEndpoint(HttpEndpointEmission.Model model) {
        var fields = ElarionManifestCodec.EncodeFields(
            model.EndpointName,
            model.HandlerNamespace,
            model.RequestTypeFqn,
            model.ResponseTypeFqn,
            model.Route,
            model.Verb,
            EncodeBool(model.UseAsParameters),
            EncodeBool(model.DisableAntiforgery),
            EncodeBool(model.ResponseIsEmpty),
            model.Description,
            EncodeBool(model.IsIdempotent),
            ElarionManifestCodec.EncodeBindingMembers(model.BindingMembers),
            // Appended (not inserted) so earlier field indices stay stable; count-gated decode below.
            model.CustomizeEndpointTypeFqn,
            EncodeBool(model.IsAllowAnonymous),
            model.ClientContract is null ? null : EncodeRpcMethod(model.ClientContract));
        // The request limit, then the HTTP API (ADR-0233): each appended only when set, or when a later field is.
        if (model.HttpApi is { } httpApi)
            return fields
                   + (model.MaxRequestBytes is { } limit ? EncodeLong(limit) : ElarionManifestCodec.EncodeFields((string?)null))
                   + ElarionManifestCodec.EncodeFields(httpApi);
        return model.MaxRequestBytes is { } maxRequestBytes ? fields + EncodeLong(maxRequestBytes) : fields;
    }

    public static string EncodeRpcMethod(RpcMethodEmission.Model model) {
        var fields = ElarionManifestCodec.EncodeFields(
            model.MethodName,
            model.HandlerNamespace,
            model.RequestTypeFqn,
            model.ResponseTypeFqn,
            model.ToolName,
            EncodeBool(model.OnRpc),
            EncodeBool(model.OnMcp),
            model.Description,
            ElarionManifestCodec.EncodeParameters(model.Parameters),
            EncodeBool(model.IsNameInferred),
            EncodeBool(model.IsIdempotent),
            EncodeBool(model.OnConnection),
            ElarionManifestCodec.EncodeErrors(model.Errors),
            // Appended (not inserted) so earlier field indices stay stable; count-gated decode below.
            model.Client is null ? null : ElarionManifestCodec.EncodeClientMetadata(model.Client),
            model.Resources is null ? null : ElarionManifestCodec.EncodeResources(model.Resources),
            EncodeBool(model.OnAgent));
        // The request limit, then the rate limit policy (ADR-0286): each appended only when set, or when a later field is.
        if (model.RateLimit is { } rateLimit)
            return fields
                   + (model.MaxRequestBytes is { } limit ? EncodeLong(limit) : ElarionManifestCodec.EncodeFields((string?)null))
                   + ElarionManifestCodec.EncodeFields(rateLimit);
        return model.MaxRequestBytes is { } maxRequestBytes ? fields + EncodeLong(maxRequestBytes) : fields;
    }

    // [RequestLimits] (ADR-0220), an appended field written only when the handler declares one.
    private static string EncodeLong(long value) {
        return ElarionManifestCodec.EncodeFields(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static bool TryDecodeLong(string? value, out long? result) {
        result = long.TryParse(value, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        return result is not null;
    }

    public static string EncodeResourceFilter(ResourceFilter filter) {
        // The SQL tier's filter has a sixth field, so the forms of the others stay as they were.
        if (filter.IsSql)
            return ElarionManifestCodec.EncodeFields(
                filter.SpecFqn,
                filter.EntityFqn,
                filter.Namespace,
                EncodeBool(filter.IsShared),
                filter.RegistrarFqn,
                EncodeBool(true));

        return filter.RegistrarFqn is null
            ? ElarionManifestCodec.EncodeFields(
                filter.SpecFqn,
                filter.EntityFqn,
                filter.Namespace,
                EncodeBool(filter.IsShared))
            // Appended (not inserted) so a public filter keeps the four-field form older readers decode.
            : ElarionManifestCodec.EncodeFields(
                filter.SpecFqn,
                filter.EntityFqn,
                filter.Namespace,
                EncodeBool(filter.IsShared),
                filter.RegistrarFqn);
    }

    public static bool TryDecodeResourceFilter(string value, out ResourceFilter? filter) {
        filter = null;
        if (!ElarionManifestCodec.TryDecodeFields(value, out var fields) || fields.Count is not (4 or 5 or 6))
            return false;
        if (fields[0] is null || fields[1] is null || fields[2] is null)
            return false;
        if (!TryDecodeBool(fields[3], out var isShared))
            return false;
        var isSql = false;
        if (fields.Count == 6 && !TryDecodeBool(fields[5], out isSql))
            return false;

        filter = new ResourceFilter(fields[0]!, fields[1]!, fields[2]!, isShared, fields.Count >= 5 ? fields[4] : null,
            isSql);
        return true;
    }

    public static string EncodePermission(Permission permission) {
        return permission.Kind is { } kind
            ? ElarionManifestCodec.EncodeFields(
                permission.Namespace, permission.Resource, permission.Verb, kind == OperationDefaults.Kind.Query ? "q" : "c")
            : ElarionManifestCodec.EncodeFields(permission.Namespace, permission.Resource, permission.Verb);
    }

    public static bool TryDecodePermission(string value, out Permission? permission) {
        permission = null;
        if (!ElarionManifestCodec.TryDecodeFields(value, out var fields) || fields.Count is not (3 or 4))
            return false;
        if (fields[0] is null || fields[1] is null || fields[2] is null)
            return false;

        OperationDefaults.Kind? kind = null;
        if (fields.Count == 4)
            switch (fields[3]) {
                case "q":
                    kind = OperationDefaults.Kind.Query;
                    break;
                case "c":
                    kind = OperationDefaults.Kind.Command;
                    break;
                default:
                    return false;
            }

        permission = new Permission(fields[0]!, fields[1]!, fields[2]!, kind);
        return true;
    }

    public static string EncodeVariant(Variant variant) {
        return ElarionManifestCodec.EncodeFields(
            variant.Namespace,
            EncodeBool(variant.IsConfiguration),
            variant.SelectorKey,
            variant.ContractFqn,
            variant.Value,
            EncodeBool(variant.IsDefault),
            EncodeBool(variant.ContractIsPublic));
    }

    public static bool TryDecodeVariant(string value, out Variant? variant) {
        variant = null;
        if (!ElarionManifestCodec.TryDecodeFields(value, out var fields) || fields.Count != 7)
            return false;
        if (fields[0] is null || fields[2] is null || fields[3] is null)
            return false;
        if (!TryDecodeBool(fields[1], out var isConfiguration) ||
            !TryDecodeBool(fields[5], out var isDefault) ||
            !TryDecodeBool(fields[6], out var contractIsPublic))
            return false;

        variant = new Variant(
            fields[0]!,
            isConfiguration,
            fields[2]!,
            fields[3]!,
            fields[4],
            isDefault,
            contractIsPublic);
        return true;
    }

    public static string EncodeSettingContainer(SettingContainer container) {
        return ElarionManifestCodec.EncodeFields(container.ContainerFqn, EncodeBool(container.IsPublic));
    }

    public static bool TryDecodeSettingContainer(string value, out SettingContainer? container) {
        container = null;
        if (!ElarionManifestCodec.TryDecodeFields(value, out var fields) || fields.Count != 2)
            return false;
        if (fields[0] is null || !TryDecodeBool(fields[1], out var isPublic))
            return false;

        container = new SettingContainer(fields[0]!, isPublic);
        return true;
    }

    public static string EncodeFeatureFlag(FeatureFlag flag) {
        return ElarionManifestCodec.EncodeFields(
            flag.Namespace,
            flag.Name,
            flag.Description,
            EncodeBool(flag.ExposeToClient),
            EncodeBool(flag.IsCode));
    }

    public static bool TryDecodeFeatureFlag(string value, out FeatureFlag? flag) {
        flag = null;
        if (!ElarionManifestCodec.TryDecodeFields(value, out var fields) || fields.Count != 5)
            return false;
        if (fields[0] is null || fields[1] is null)
            return false;
        if (!TryDecodeBool(fields[3], out var exposeToClient) || !TryDecodeBool(fields[4], out var isCode))
            return false;

        flag = new FeatureFlag(fields[0]!, fields[1]!, fields[2], exposeToClient, isCode);
        return true;
    }

    public static string EncodePermissionSet(PermissionSet set) {
        return ElarionManifestCodec.EncodeFields(
            set.ModuleName, set.Name, set.Label, set.Description, EncodeNames(set.Permissions));
    }

    public static bool TryDecodePermissionSet(string value, out PermissionSet? set) {
        set = null;
        if (!ElarionManifestCodec.TryDecodeFields(value, out var fields) || fields.Count != 5)
            return false;
        if (fields[0] is null || fields[1] is null || fields[2] is null || !TryDecodeNames(fields[4], out var permissions))
            return false;

        set = new PermissionSet(fields[0]!, fields[1]!, fields[2]!, fields[3], permissions);
        return true;
    }

    public static string EncodeRole(Role role) {
        return ElarionManifestCodec.EncodeFields(role.Namespace, role.Value);
    }

    public static bool TryDecodeRole(string value, out Role? role) {
        role = null;
        if (!ElarionManifestCodec.TryDecodeFields(value, out var fields) || fields.Count != 2)
            return false;
        if (fields[0] is null || fields[1] is null)
            return false;

        role = new Role(fields[0]!, fields[1]!);
        return true;
    }

    public static bool TryDecodeModule(string value, out Module? module) {
        module = null;
        if (!ElarionManifestCodec.TryDecodeFields(value, out var fields) || fields.Count is not (7 or 8 or 9 or 10 or 11 or 12))
            return false;
        if (fields[0] is null || fields[1] is null || fields[2] is null)
            return false;
        if (!TryDecodeNames(fields[3], out var dependsOn) ||
            !TryDecodeBool(fields[4], out var hasConfigureServices) ||
            !TryDecodeBool(fields[5], out var hasMapEndpoints) ||
            !TryDecodeBool(fields[6], out var hasConfigureEndpointGroup))
            return false;

        var databaseParts = EquatableArray<DatabasePart>.Empty;
        if (fields.Count > 9 && fields[9] is not null && !TryDecodeDatabaseParts(fields[9], out databaseParts))
            return false;

        var optIn = false;
        if (fields.Count > 11 && !TryDecodeBool(fields[11], out optIn))
            return false;

        module = new Module(
            fields[0]!,
            fields[1]!,
            fields[2]!,
            dependsOn,
            hasConfigureServices,
            hasMapEndpoints,
            hasConfigureEndpointGroup,
            fields.Count > 7 ? fields[7] : null,
            fields.Count > 8 ? fields[8] : null,
            databaseParts,
            fields.Count > 10 ? fields[10] : null,
            optIn);
        return true;
    }

    public static string EncodeModulePart(ModulePart part) {
        return ElarionManifestCodec.EncodeFields(part.ModuleName, part.RegistrarFqn, EncodeNames(part.DependsOn));
    }

    public static bool TryDecodeModulePart(string value, out ModulePart? part) {
        part = null;
        if (!ElarionManifestCodec.TryDecodeFields(value, out var fields) || fields.Count != 3)
            return false;
        if (fields[0] is null || fields[1] is null || !TryDecodeNames(fields[2], out var dependsOn))
            return false;

        part = new ModulePart(fields[0]!, fields[1]!, dependsOn);
        return true;
    }

    // A list of module names, as one nested field list.
    private static string EncodeNames(EquatableArray<string> names) {
        return ElarionManifestCodec.EncodeFields(names.ToArray<string?>());
    }

    private static bool TryDecodeNames(string? value, out EquatableArray<string> names) {
        names = EquatableArray<string>.Empty;
        if (value is null || !ElarionManifestCodec.TryDecodeFields(value, out var fields))
            return false;

        var result = new List<string>(fields.Count);
        foreach (var field in fields) {
            if (field is null)
                return false;

            result.Add(field);
        }

        names = result.ToEquatableArray();
        return true;
    }

    public static bool TryDecodeHttpEndpoint(string value, out HttpEndpointEmission.Model? model) {
        model = null;
        // 12 fields = an assembly built before the CustomizeEndpoint hook existed; decode it with no hook (that
        // compilation could not have declared one) instead of dropping its endpoints. 13 fields = built before the
        // anonymous flag existed; its routes carry no IAllowAnonymous, as they did then. 14 fields = built before the
        // client contract existed (ADR-0219); its endpoints are mapped but not in the schema. 16 fields = the handler
        // declares a request limit (ADR-0220). 17 fields = the handler declares an HTTP API (ADR-0233), and the request
        // limit may be null.
        if (!ElarionManifestCodec.TryDecodeFields(value, out var fields) || fields.Count is not (12 or 13 or 14 or 15 or 16 or 17))
            return false;
        if (fields[0] is null || fields[1] is null || fields[2] is null || fields[3] is null ||
            fields[4] is null || fields[5] is null || fields[11] is null)
            return false;

        if (!TryDecodeBool(fields[6], out var useAsParameters) ||
            !TryDecodeBool(fields[7], out var disableAntiforgery) ||
            !TryDecodeBool(fields[8], out var responseIsEmpty) ||
            !TryDecodeBool(fields[10], out var isIdempotent) ||
            !ElarionManifestCodec.TryDecodeBindingMembers(fields[11]!, out var bindingMembers))
            return false;

        var isAllowAnonymous = false;
        if (fields.Count >= 14 && !TryDecodeBool(fields[13], out isAllowAnonymous))
            return false;

        RpcMethodEmission.Model? clientContract = null;
        if (fields.Count >= 15 && fields[14] is { } encodedContract &&
            !TryDecodeRpcMethod(encodedContract, out clientContract))
            return false;

        long? maxRequestBytes = null;
        if (fields.Count >= 16 && (fields.Count == 16 || fields[15] is not null) && !TryDecodeLong(fields[15], out maxRequestBytes))
            return false;

        model = new HttpEndpointEmission.Model(
            fields[0]!,
            fields[1]!,
            fields[2]!,
            fields[3]!,
            fields[4]!,
            fields[5]!,
            useAsParameters,
            disableAntiforgery,
            responseIsEmpty,
            fields[9],
            isIdempotent,
            bindingMembers,
            fields.Count >= 13 ? fields[12] : null,
            isAllowAnonymous,
            clientContract,
            maxRequestBytes,
            fields.Count == 17 ? fields[16] : null);
        return true;
    }

    public static bool TryDecodeRpcMethod(string value, out RpcMethodEmission.Model? model) {
        model = null;
        // 13 fields = an assembly built before client metadata existed; its operations export no requirements.
        // 14 = before resources existed (ADR-0124); its operations' resources are unknown.
        // 15 = before the agent surface existed (ADR-0207); its operations are not offered to agents.
        // 17 = the handler declares a request limit (ADR-0220).
        // 18 = it names a rate limit policy (ADR-0286), and the request limit may be null.
        if (!ElarionManifestCodec.TryDecodeFields(value, out var fields) || fields.Count is not (13 or 14 or 15 or 16 or 17 or 18))
            return false;
        if (fields[0] is null || fields[1] is null || fields[2] is null || fields[3] is null ||
            fields[8] is null || fields[9] is null || fields[10] is null || fields[12] is null)
            return false;

        if (!TryDecodeBool(fields[5], out var onRpc) ||
            !TryDecodeBool(fields[6], out var onMcp) ||
            !ElarionManifestCodec.TryDecodeParameters(fields[8]!, out var parameters) ||
            !TryDecodeBool(fields[9], out var isNameInferred) ||
            !TryDecodeBool(fields[10], out var isIdempotent) ||
            !TryDecodeBool(fields[11], out var onConnection) ||
            !ElarionManifestCodec.TryDecodeErrors(fields[12]!, out var errors))
            return false;

        RpcMethodEmission.ClientMetadata? client = null;
        if (fields.Count >= 14 && fields[13] is { } encodedClient &&
            !ElarionManifestCodec.TryDecodeClientMetadata(encodedClient, out client))
            return false;

        RpcMethodEmission.ResourceDeclaration? resources = null;
        if (fields.Count >= 15 && fields[14] is { } encodedResources &&
            !ElarionManifestCodec.TryDecodeResources(encodedResources, out resources))
            return false;

        var onAgent = false;
        if (fields.Count >= 16 && !TryDecodeBool(fields[15], out onAgent))
            return false;

        long? maxRequestBytes = null;
        if (fields.Count >= 17 && (fields.Count == 17 || fields[16] is not null) && !TryDecodeLong(fields[16], out maxRequestBytes))
            return false;

        model = new RpcMethodEmission.Model(
            fields[0]!,
            fields[1]!,
            fields[2]!,
            fields[3]!,
            fields[4],
            onRpc,
            onMcp,
            onConnection,
            fields[7],
            parameters.ToEquatableArray(),
            isNameInferred,
            isIdempotent,
            errors.ToEquatableArray(),
            Client: client,
            Resources: resources,
            OnAgent: onAgent,
            MaxRequestBytes: maxRequestBytes,
            RateLimit: fields.Count == 18 ? fields[17] : null);
        return true;
    }

    private static string EncodeBool(bool value) {
        return value ? "1" : "0";
    }

    private static bool TryDecodeBool(string? value, out bool result) {
        switch (value) {
            case "1":
                result = true;
                return true;
            case "0":
                result = false;
                return true;
            default:
                result = false;
                return false;
        }
    }
}

internal static class ElarionManifestCodec {
    public static string EncodeFields(params string?[] fields) {
        var result = new System.Text.StringBuilder();
        foreach (var field in fields) {
            if (field is null) {
                result.Append("-1:");
                continue;
            }

            result.Append(field.Length);
            result.Append(':');
            result.Append(field);
        }

        return result.ToString();
    }

    public static bool TryDecodeFields(string value, out IReadOnlyList<string?> fields) {
        var result = new List<string?>();
        var index = 0;
        while (index < value.Length) {
            var lengthStart = index;
            if (value[index] == '-')
                index++;

            while (index < value.Length && char.IsDigit(value[index]))
                index++;

            if (index == lengthStart || index >= value.Length || value[index] != ':') {
                fields = [];
                return false;
            }

            if (!int.TryParse(value.Substring(lengthStart, index - lengthStart), out var length)) {
                fields = [];
                return false;
            }

            index++;
            if (length == -1) {
                result.Add(null);
                continue;
            }

            if (length < 0 || index + length > value.Length) {
                fields = [];
                return false;
            }

            result.Add(value.Substring(index, length));
            index += length;
        }

        fields = result;
        return true;
    }

    public static string EncodeParameters(IReadOnlyList<RpcMethodEmission.ParameterDescription> parameters) {
        var fields = new string?[parameters.Count * 2];
        for (var i = 0; i < parameters.Count; i++) {
            fields[i * 2] = parameters[i].PropertyName;
            fields[i * 2 + 1] = parameters[i].Description;
        }

        return EncodeFields(fields);
    }

    public static bool TryDecodeParameters(string value,
        out IReadOnlyList<RpcMethodEmission.ParameterDescription> parameters) {
        parameters = [];
        if (!TryDecodeFields(value, out var fields) || fields.Count % 2 != 0)
            return false;

        var result = new List<RpcMethodEmission.ParameterDescription>();
        for (var i = 0; i < fields.Count; i += 2) {
            if (fields[i] is null || fields[i + 1] is null)
                return false;

            result.Add(new RpcMethodEmission.ParameterDescription(fields[i]!, fields[i + 1]!));
        }

        parameters = result;
        return true;
    }

    public static string EncodeErrors(IReadOnlyList<ErrorContractDiscovery.ErrorDeclaration> errors) {
        var fields = new string?[errors.Count * 3];
        for (var i = 0; i < errors.Count; i++) {
            fields[i * 3] = errors[i].Code;
            // A decision's answer shape rides in the kind field ("DecisionRequired;1|a,b"), so the three-field layout an
            // older generator reads stays unchanged for every other error.
            fields[i * 3 + 1] = errors[i].Decision is { } decision ? errors[i].Kind + ";" + decision : errors[i].Kind;
            fields[i * 3 + 2] = errors[i].DataTypeFqn;
        }

        return EncodeFields(fields);
    }

    public static bool TryDecodeErrors(string value,
        out IReadOnlyList<ErrorContractDiscovery.ErrorDeclaration> errors) {
        errors = [];
        if (!TryDecodeFields(value, out var fields) || fields.Count % 3 != 0)
            return false;

        var result = new List<ErrorContractDiscovery.ErrorDeclaration>();
        for (var i = 0; i < fields.Count; i += 3) {
            if (fields[i] is null || fields[i + 1] is null)
                return false;

            var kind = fields[i + 1]!;
            var separator = kind.IndexOf(';');
            result.Add(separator < 0
                ? new ErrorContractDiscovery.ErrorDeclaration(fields[i]!, kind, fields[i + 2])
                : new ErrorContractDiscovery.ErrorDeclaration(fields[i]!, kind.Substring(0, separator), fields[i + 2],
                    kind.Substring(separator + 1)));
        }

        errors = result;
        return true;
    }

    /// <summary>
    /// Encodes an operation's client metadata as one nested blob: the three flags, then the permissions, roles and
    /// flattened key/value tags as nested blobs of their own, then — only when there are any — the member-scoped
    /// permissions.
    /// </summary>
    public static string EncodeResources(RpcMethodEmission.ResourceDeclaration resources) {
        return EncodeFields(
            resources.IsQuery ? "1" : "0",
            resources.IncludeNameResource ? "1" : "0",
            resources.IsExplicit ? "1" : "0",
            EncodeFields(resources.Declared.ToArray()));
    }

    public static bool TryDecodeResources(string value, out RpcMethodEmission.ResourceDeclaration? resources) {
        resources = null;
        if (!TryDecodeFields(value, out var fields) || fields.Count != 4 || fields[3] is null ||
            !TryDecodeFields(fields[3]!, out var declared) || declared.Any(static resource => resource is null))
            return false;

        resources = new RpcMethodEmission.ResourceDeclaration(
            fields[0] == "1", fields[1] == "1", declared.Select(static resource => resource!).ToEquatableArray(),
            fields[2] == "1");
        return true;
    }

    public static string EncodeClientMetadata(RpcMethodEmission.ClientMetadata client) {
        var tags = new string?[client.Tags.Count * 2];
        for (var i = 0; i < client.Tags.Count; i++) {
            tags[i * 2] = client.Tags[i].Key;
            tags[i * 2 + 1] = client.Tags[i].Value;
        }

        var fields = new List<string?> {
            client.AllowAnonymous ? "1" : "0",
            client.RequiresAuthentication ? "1" : "0",
            client.HasServerChecks ? "1" : "0",
            EncodeFields(client.Permissions.ToArray()),
            EncodeFields(client.Roles.ToArray()),
            EncodeFields(tags)
        };
        // The member-scoped permissions ride in a seventh field and the permissions with alternatives in an eighth, each
        // only when there are any, so a manifest without them stays byte-identical and readable by a generator that
        // predates them.
        if (!client.MemberPermissions.IsEmpty || !client.AnyOfPermissions.IsEmpty)
            fields.Add(EncodeFields(client.MemberPermissions.Select(EncodeMemberPermission).ToArray()));
        if (!client.AnyOfPermissions.IsEmpty)
            fields.Add(EncodeFields(
                client.AnyOfPermissions.Select(static permissions => (string?)EncodeFields(permissions.ToArray())).ToArray()));

        return EncodeFields(fields.ToArray());
    }

    // One member-scoped permission: the member path, the flattened enum member/permission pairs, the AnyOf expressions.
    private static string? EncodeMemberPermission(RpcMethodEmission.ClientMemberPermission permission) {
        var values = new string?[permission.Values.Count * 2];
        for (var i = 0; i < permission.Values.Count; i++) {
            values[i * 2] = permission.Values[i].EnumMember;
            values[i * 2 + 1] = permission.Values[i].Permission;
        }

        return EncodeFields(permission.Member, EncodeFields(values), EncodeFields(permission.AnyOf.ToArray()));
    }

    private static bool TryDecodeMemberPermissions(string value,
        out EquatableArray<RpcMethodEmission.ClientMemberPermission> permissions) {
        permissions = EquatableArray<RpcMethodEmission.ClientMemberPermission>.Empty;
        if (!TryDecodeFields(value, out var entries))
            return false;

        var result = new List<RpcMethodEmission.ClientMemberPermission>(entries.Count);
        foreach (var entry in entries) {
            if (entry is null || !TryDecodeFields(entry, out var fields) || fields.Count != 3 ||
                fields[0] is null || fields[1] is null || fields[2] is null ||
                !TryDecodeFields(fields[1]!, out var values) || values.Count % 2 != 0 || values.Any(static v => v is null) ||
                !TryDecodeFields(fields[2]!, out var anyOf) || anyOf.Any(static a => a is null))
                return false;

            var decodedValues = new List<MemberPermissionDiscovery.PermissionValue>(values.Count / 2);
            for (var i = 0; i < values.Count; i += 2)
                decodedValues.Add(new MemberPermissionDiscovery.PermissionValue(values[i]!, values[i + 1]!));

            result.Add(new RpcMethodEmission.ClientMemberPermission(
                fields[0]!, decodedValues.ToEquatableArray(), anyOf.Select(static a => a!).ToEquatableArray()));
        }

        permissions = result.ToEquatableArray();
        return true;
    }

    private static bool TryDecodeAnyOfPermissions(string value, out EquatableArray<EquatableArray<string>> permissions) {
        permissions = EquatableArray<EquatableArray<string>>.Empty;
        if (!TryDecodeFields(value, out var entries))
            return false;

        var result = new List<EquatableArray<string>>(entries.Count);
        foreach (var entry in entries) {
            if (entry is null || !TryDecodeFields(entry, out var alternatives) || alternatives.Any(static a => a is null))
                return false;

            result.Add(alternatives.Select(static a => a!).ToEquatableArray());
        }

        permissions = result.ToEquatableArray();
        return true;
    }

    public static bool TryDecodeClientMetadata(string value, out RpcMethodEmission.ClientMetadata? client) {
        client = null;
        if (!TryDecodeFields(value, out var fields) || fields.Count is not (6 or 7 or 8) ||
            fields[3] is null || fields[4] is null || fields[5] is null ||
            !TryDecodeFields(fields[3]!, out var permissions) || permissions.Any(static p => p is null) ||
            !TryDecodeFields(fields[4]!, out var roles) || roles.Any(static r => r is null) ||
            !TryDecodeFields(fields[5]!, out var tags) || tags.Count % 2 != 0 || tags.Any(static t => t is null))
            return false;

        if (fields[0] is not ("0" or "1") || fields[1] is not ("0" or "1") || fields[2] is not ("0" or "1"))
            return false;

        var decodedTags = new List<RpcMethodEmission.ClientTag>(tags.Count / 2);
        for (var i = 0; i < tags.Count; i += 2)
            decodedTags.Add(new RpcMethodEmission.ClientTag(tags[i]!, tags[i + 1]!));

        var memberPermissions = EquatableArray<RpcMethodEmission.ClientMemberPermission>.Empty;
        if (fields.Count >= 7 && (fields[6] is null || !TryDecodeMemberPermissions(fields[6]!, out memberPermissions)))
            return false;

        var anyOfPermissions = EquatableArray<EquatableArray<string>>.Empty;
        if (fields.Count == 8 && (fields[7] is null || !TryDecodeAnyOfPermissions(fields[7]!, out anyOfPermissions)))
            return false;

        client = new RpcMethodEmission.ClientMetadata(
            fields[0] == "1",
            fields[1] == "1",
            permissions.Select(static p => p!).ToEquatableArray(),
            roles.Select(static r => r!).ToEquatableArray(),
            fields[2] == "1",
            decodedTags.ToEquatableArray(),
            anyOfPermissions,
            memberPermissions);
        return true;
    }

    private const int BindingMemberFieldCount = 11;

    /// <summary>
    /// Encodes the binding-member classification (ADR-0071) as one nested length-prefixed blob per endpoint —
    /// eleven fields per member, flattened in member order, so the outer field framing stays name-safe. The
    /// last field is itself a nested blob: the member's copied validation-attribute applications.
    /// </summary>
    public static string EncodeBindingMembers(EquatableArray<HttpEndpointEmission.BindingMember> members) {
        var fields = new string?[members.Count * BindingMemberFieldCount];
        for (var i = 0; i < members.Count; i++) {
            var member = members[i];
            var at = i * BindingMemberFieldCount;
            fields[at] = member.MemberName;
            fields[at + 1] = member.LookupName;
            fields[at + 2] = member.Source.ToString();
            fields[at + 3] = member.Parse.ToString();
            fields[at + 4] = member.ValueTypeFqn;
            fields[at + 5] = member.DeclaredNullable ? "1" : "0";
            fields[at + 6] = member.IsRequired ? "1" : "0";
            fields[at + 7] = member.IsCtorParameter ? "1" : "0";
            fields[at + 8] = member.UseDefaultsFallback ? "1" : "0";
            fields[at + 9] = member.DefaultLiteral;
            fields[at + 10] = EncodeFields(member.ValidationAttributes.ToArray());
        }

        return EncodeFields(fields);
    }

    public static bool TryDecodeBindingMembers(string value,
        out EquatableArray<HttpEndpointEmission.BindingMember> members) {
        members = EquatableArray<HttpEndpointEmission.BindingMember>.Empty;
        if (!TryDecodeFields(value, out var fields) || fields.Count % BindingMemberFieldCount != 0)
            return false;

        var result = System.Collections.Immutable.ImmutableArray
            .CreateBuilder<HttpEndpointEmission.BindingMember>(fields.Count / BindingMemberFieldCount);
        for (var i = 0; i < fields.Count; i += BindingMemberFieldCount) {
            if (fields[i] is null || fields[i + 1] is null || fields[i + 2] is null || fields[i + 3] is null
                || fields[i + 4] is null || fields[i + 5] is null || fields[i + 6] is null
                || fields[i + 7] is null || fields[i + 8] is null || fields[i + 10] is null)
                return false;

            if (!Enum.TryParse<HttpEndpointEmission.BindingSource>(fields[i + 2], out var source) ||
                !Enum.TryParse<HttpEndpointEmission.BindingParse>(fields[i + 3], out var parse))
                return false;

            if (!TryDecodeValidationAttributes(fields[i + 10]!, out var validationAttributes))
                return false;

            result.Add(new HttpEndpointEmission.BindingMember(
                fields[i]!,
                fields[i + 1]!,
                source,
                parse,
                fields[i + 4]!,
                fields[i + 5] == "1",
                fields[i + 6] == "1",
                fields[i + 7] == "1",
                fields[i + 8] == "1",
                fields[i + 9],
                validationAttributes));
        }

        members = result.MoveToImmutable().ToEquatableArray();
        return true;
    }

    private static bool TryDecodeValidationAttributes(string value, out EquatableArray<string> attributes) {
        attributes = EquatableArray<string>.Empty;
        if (!TryDecodeFields(value, out var fields))
            return false;

        var result = System.Collections.Immutable.ImmutableArray.CreateBuilder<string>(fields.Count);
        foreach (var field in fields) {
            if (field is null)
                return false;

            result.Add(field);
        }

        attributes = result.MoveToImmutable().ToEquatableArray();
        return true;
    }
}

/// <summary>
/// The outcome of reading one referenced assembly's Elarion manifest: the decoded <see cref="ElarionManifest.Data"/>
/// plus an optional <see cref="DiagnosticInfo"/> when the assembly advertises an unsupported schema version (in
/// which case <see cref="Data"/> is <see cref="ElarionManifest.Data.Empty"/>, so no entry is misparsed). The
/// diagnostic is carried as data — the consuming generator reports it — keeping the reader a pure transform.
/// </summary>
internal readonly record struct ManifestReadResult(ElarionManifest.Data Data, DiagnosticInfo? Diagnostic);

internal static class ElarionManifestReader {
    public static ManifestReadResult Read(MetadataReference reference, CancellationToken ct) {
        var modules = new List<ElarionManifest.Module>();
        var moduleEndpointHooks = new List<ElarionManifest.ModuleEndpoints>();
        var httpEndpoints = new List<HttpEndpointEmission.Model>();
        var rpcMethods = new List<RpcMethodEmission.Model>();
        var resourceFilters = new List<ElarionManifest.ResourceFilter>();
        var permissions = new List<ElarionManifest.Permission>();
        var roles = new List<ElarionManifest.Role>();
        var variants = new List<ElarionManifest.Variant>();
        var settingContainers = new List<ElarionManifest.SettingContainer>();
        var featureFlags = new List<ElarionManifest.FeatureFlag>();
        var moduleParts = new List<ElarionManifest.ModulePart>();
        var permissionSets = new List<ElarionManifest.PermissionSet>();

        var entries = AssemblyMetadataReader.ReadRawEntries(reference, ct);

        string? schemaVersion = null;
        var hasElarionEntries = false;
        foreach (var (key, value) in entries) {
            if (key == ElarionManifest.SchemaKey) {
                schemaVersion = value;
                continue;
            }

            if (IsElarionManifestKey(key))
                hasElarionEntries = true;
        }

        // A version we do not understand (or Elarion entries with no advertised version at all) means a format we
        // may misparse. Skip the whole assembly's manifest and surface it loudly, since silently dropping
        // permission/role entries would weaken authorization.
        if ((schemaVersion is not null && schemaVersion != ElarionManifest.SchemaVersion)
            || (schemaVersion is null && hasElarionEntries)) {
            var diagnostic = DiagnosticInfo.Create(
                ElarionManifest.UnsupportedManifestSchema,
                LocationInfo.From((Location?)null),
                DescribeReference(reference),
                schemaVersion ?? "<none>",
                ElarionManifest.SchemaVersion);
            return new ManifestReadResult(ElarionManifest.Data.Empty, diagnostic);
        }

        foreach (var (key, value) in entries)
            AddEntry(
                key, value, modules, moduleEndpointHooks, httpEndpoints, rpcMethods, resourceFilters, permissions,
                roles, variants, settingContainers, featureFlags, moduleParts, permissionSets);

        return new ManifestReadResult(
            CreateData(
                modules, moduleEndpointHooks, httpEndpoints, rpcMethods, resourceFilters, permissions, roles,
                variants, settingContainers, featureFlags, moduleParts, permissionSets),
            null);
    }

    private static bool IsElarionManifestKey(string key) {
        return key is ElarionManifest.ModuleKey
            or ElarionManifest.ModulePartKey
            or ElarionManifest.ModuleEndpointsKey
            or ElarionManifest.HttpEndpointKey
            or ElarionManifest.RpcMethodKey
            or ElarionManifest.ResourceFilterKey
            or ElarionManifest.PermissionKey
            or ElarionManifest.RoleKey
            or ElarionManifest.PermissionSetKey
            or ElarionManifest.VariantKey
            or ElarionManifest.SettingContainerKey
            or ElarionManifest.FeatureFlagKey;
    }

    private static string DescribeReference(MetadataReference reference) {
        if (reference is CompilationReference compilationReference)
            return compilationReference.Compilation.AssemblyName ?? "<unknown>";

        return string.IsNullOrEmpty(reference.Display) ? "<unknown>" : reference.Display!;
    }

    private static ElarionManifest.Data CreateData(
        List<ElarionManifest.Module> modules,
        List<ElarionManifest.ModuleEndpoints> moduleEndpointHooks,
        List<HttpEndpointEmission.Model> httpEndpoints,
        List<RpcMethodEmission.Model> rpcMethods,
        List<ElarionManifest.ResourceFilter> resourceFilters,
        List<ElarionManifest.Permission> permissions,
        List<ElarionManifest.Role> roles,
        List<ElarionManifest.Variant> variants,
        List<ElarionManifest.SettingContainer> settingContainers,
        List<ElarionManifest.FeatureFlag> featureFlags,
        List<ElarionManifest.ModulePart> moduleParts,
        List<ElarionManifest.PermissionSet> permissionSets) {
        return ElarionManifest.Data.Combine(
        [
            new ElarionManifest.Data(
                modules, moduleEndpointHooks, httpEndpoints, rpcMethods, resourceFilters, permissions, roles,
                variants, settingContainers, featureFlags, moduleParts, permissionSets)
        ]);
    }

    private static void AddEntry(
        string key,
        string value,
        List<ElarionManifest.Module> modules,
        List<ElarionManifest.ModuleEndpoints> moduleEndpointHooks,
        List<HttpEndpointEmission.Model> httpEndpoints,
        List<RpcMethodEmission.Model> rpcMethods,
        List<ElarionManifest.ResourceFilter> resourceFilters,
        List<ElarionManifest.Permission> permissions,
        List<ElarionManifest.Role> roles,
        List<ElarionManifest.Variant> variants,
        List<ElarionManifest.SettingContainer> settingContainers,
        List<ElarionManifest.FeatureFlag> featureFlags,
        List<ElarionManifest.ModulePart> moduleParts,
        List<ElarionManifest.PermissionSet> permissionSets) {
        switch (key) {
            case ElarionManifest.SchemaKey:
                break;
            case ElarionManifest.ModulePartKey:
                if (ElarionManifest.TryDecodeModulePart(value, out var part) && part is not null)
                    moduleParts.Add(part);
                break;
            case ElarionManifest.ModuleKey:
                if (ElarionManifest.TryDecodeModule(value, out var moduleEntry) && moduleEntry is not null)
                    modules.Add(moduleEntry);
                break;
            case ElarionManifest.ModuleEndpointsKey:
                if (ElarionManifest.TryDecodeModuleEndpoints(value, out var moduleEndpointsEntry)
                    && moduleEndpointsEntry is not null)
                    moduleEndpointHooks.Add(moduleEndpointsEntry);

                break;
            case ElarionManifest.HttpEndpointKey:
                if (ElarionManifest.TryDecodeHttpEndpoint(value, out var httpEndpoint) && httpEndpoint is not null)
                    httpEndpoints.Add(httpEndpoint);
                break;
            case ElarionManifest.RpcMethodKey:
                if (ElarionManifest.TryDecodeRpcMethod(value, out var rpcMethod) && rpcMethod is not null)
                    rpcMethods.Add(rpcMethod);
                break;
            case ElarionManifest.ResourceFilterKey:
                if (ElarionManifest.TryDecodeResourceFilter(value, out var resourceFilter) &&
                    resourceFilter is not null)
                    resourceFilters.Add(resourceFilter);
                break;
            case ElarionManifest.PermissionKey:
                if (ElarionManifest.TryDecodePermission(value, out var permission) && permission is not null)
                    permissions.Add(permission);
                break;
            case ElarionManifest.RoleKey:
                if (ElarionManifest.TryDecodeRole(value, out var role) && role is not null)
                    roles.Add(role);
                break;
            case ElarionManifest.PermissionSetKey:
                if (ElarionManifest.TryDecodePermissionSet(value, out var permissionSet) && permissionSet is not null)
                    permissionSets.Add(permissionSet);
                break;
            case ElarionManifest.VariantKey:
                if (ElarionManifest.TryDecodeVariant(value, out var variant) && variant is not null)
                    variants.Add(variant);
                break;
            case ElarionManifest.SettingContainerKey:
                if (ElarionManifest.TryDecodeSettingContainer(value, out var settingContainer)
                    && settingContainer is not null)
                    settingContainers.Add(settingContainer);
                break;
            case ElarionManifest.FeatureFlagKey:
                if (ElarionManifest.TryDecodeFeatureFlag(value, out var featureFlag) && featureFlag is not null)
                    featureFlags.Add(featureFlag);
                break;
        }
    }
}
