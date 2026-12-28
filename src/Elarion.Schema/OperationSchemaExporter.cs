using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Features;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Validation;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Schema;

/// <summary>Whether a schema describes data the server reads (a request) or writes (a response, event or error payload).</summary>
internal enum SchemaDirection {
    /// <summary>Data the server reads; members with a default value are optional to send.</summary>
    Request,

    /// <summary>Data the server writes; every non-nullable member is always written.</summary>
    Response
}

/// <summary>
/// Generates the operation schema (<c>rpc-schema.json</c>): every operation of the operation wire with its request,
/// response, declared errors and client metadata, the prefix the host maps the operations at, and the capability
/// vocabulary. The generated TypeScript client is built from it. An export filtered to one module
/// (<see cref="OperationSchemaExportOptions.Module"/>) holds that module's operations and vocabulary only (ADR-0162).
/// </summary>
public static class OperationSchemaExporter {
    // JSON Schema export has no System.Text.Json source-gen equivalent — JsonSchemaExporter walks type metadata
    // reflectively — so this whole surface is build-time-only and inherently reflection/dynamic-code dependent.
    // The requirement is declared honestly here and flows to callers (the build-time schema tool, MCP tool-schema
    // registration) rather than being silently suppressed.
    internal const string SchemaReflectionMessage =
        "JSON Schema export reflects over the request/response types; it is a build-time operation and is not supported under trimming or Native AOT.";

    /// <summary>
    /// Generates the schema of a built host from its services: its frozen <see cref="OperationDispatcher"/>, its
    /// serializer options, and every input of the capability vocabulary <paramref name="exportOptions"/> leaves unset
    /// (the client capability manifest, the feature flags, the permission catalog, the client-event topics, the
    /// modules' constants and each method's handler type), as the schema generation tool reads them. The host need
    /// not be started: a module's reference host, a test project, exports its module's schema this way (ADR-0202).
    /// </summary>
    /// <param name="services">The services of a host composed with <c>AddElarion</c>.</param>
    /// <param name="exportOptions">
    /// The module filter and the prefix, and any vocabulary input to use instead of the host's. The prefix is not read
    /// from the services: a host's mapped endpoints are ASP.NET's, which this package does not reference.
    /// </param>
    /// <returns>A formatted JSON string containing the schema document.</returns>
    /// <example>
    /// <code>
    /// using var host = ReferenceHost.Compose("Host=unused").Build();
    /// var schema = OperationSchemaExporter.Generate(host.Services, new OperationSchemaExportOptions { Module = "TimeTracking" });
    /// </code>
    /// </example>
    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    [RequiresDynamicCode(SchemaReflectionMessage)]
    public static string Generate(IServiceProvider services, OperationSchemaExportOptions? exportOptions = null) {
        ArgumentNullException.ThrowIfNull(services);
        var registry = services.GetService<OperationDispatcher>()
                       ?? throw new InvalidOperationException(
                           "The host registered no OperationDispatcher: compose it with builder.AddElarion().");
        var options = exportOptions ?? new OperationSchemaExportOptions();
        options = options with {
            ClientCapabilities = options.ClientCapabilities ?? services.GetService<ClientCapabilityManifest>(),
            FeatureFlags = options.FeatureFlags ?? services.GetService<IFeatureFlagCatalog>(),
            PermissionCatalog = options.PermissionCatalog ?? services.GetService<IPermissionCatalog>(),
            SnapshotSections = options.SnapshotSections ?? [.. services.GetServices<ClientSnapshotSection>()],
            ClientEventTopics = options.ClientEventTopics ?? services.GetService<ClientEventTopicManifest>(),
            ClientConstants = options.ClientConstants ?? services.GetService<IEnumerable<ModuleClientConstants>>()?.ToList(),
            HandlerTypes = options.HandlerTypes ?? ResolveHandlerTypes(registry, options.HttpEndpoints ?? [], services)
        };
        return Generate(registry, services.GetService<IElarionJsonSerialization>()?.Options, options);
    }

    // Each handler registers its HandlerMetadata keyed by its request type; a hand-wired route has none.
    private static Dictionary<Type, Type>? ResolveHandlerTypes(
        OperationDispatcher registry, IReadOnlyList<HttpEndpointContract> endpoints, IServiceProvider services) {
        if (services is not IKeyedServiceProvider keyed) return null;

        var handlerTypes = new Dictionary<Type, Type>();
        foreach (var requestType in registry.AllRoutes.Select(static route => route.RequestType)
                     .Concat(endpoints.Select(static endpoint => endpoint.RequestType)))
            if (keyed.GetKeyedService(typeof(HandlerMetadata), requestType) is HandlerMetadata metadata)
                handlerTypes[requestType] = metadata.HandlerType;

        return handlerTypes;
    }

    /// <summary>
    /// Generates the schema from the operations of the host's <see cref="OperationDispatcher"/> that are on the operation
    /// wire (<see cref="OperationTransports.Rpc"/>).
    /// </summary>
    /// <param name="registry">The host's frozen dispatcher.</param>
    /// <param name="jsonOptions">Optional serializer options (used for type info resolution).</param>
    /// <param name="exportOptions">The vocabulary, the mapped prefix and an optional module filter.</param>
    /// <returns>A formatted JSON string containing the schema document.</returns>
    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    [RequiresDynamicCode(SchemaReflectionMessage)]
    public static string Generate(
        OperationDispatcher registry,
        JsonSerializerOptions? jsonOptions = null,
        OperationSchemaExportOptions? exportOptions = null) {
        ArgumentNullException.ThrowIfNull(registry);
        var options = CreateSchemaOptions(jsonOptions);
        var module = exportOptions?.Module;
        IReadOnlyList<OperationRoute> methods;
        try {
            methods = registry.RoutesFor(OperationTransports.Rpc)
                .Where(route => module is null || string.Equals(route.Client?.Module, module, StringComparison.Ordinal))
                .OrderBy(static route => route.Name, StringComparer.Ordinal)
                .ToList();
        }
        catch (InvalidOperationException ex) {
            throw new InvalidOperationException(
                "Cannot export the operation schema because the dispatcher is not frozen. Call Freeze() after registering all operations.",
                ex);
        }

        var httpApis = (exportOptions?.HttpEndpoints ?? []).Where(static endpoint => endpoint is { OnOperationWire: true, HttpApi: not null })
            .ToLookup(static endpoint => endpoint.RequestType, static endpoint => endpoint.HttpApi);
        var endpoints = (exportOptions?.HttpEndpoints ?? [])
            .Where(static endpoint => !endpoint.OnOperationWire)
            .Where(endpoint => module is null || string.Equals(endpoint.Client?.Module, module, StringComparison.Ordinal))
            .OrderBy(static endpoint => endpoint.Name, StringComparer.Ordinal)
            .ToList();
        // A module may have HTTP endpoints alone (ADR-0219): its schema then has no operation.
        if (methods.Count == 0 && endpoints.Count == 0)
            throw new InvalidOperationException(module is null
                ? "Cannot export the operation schema because the dispatcher has no operation on the operation wire."
                : $"Cannot export the operation schema of module '{module}': it has no operation on the operation wire, or no module of that name is composed.");

        // Constants, presets and sort keys are values, not schemas: they are written with the canonical options, plus a
        // reflection fallback for value types no source-generated context lists (an int[] constant, say).
        var valueOptions = CreateValueOptions(options);
        var methodsObj = new JsonObject();
        foreach (var route in methods) {
            var requestSchema = BuildSchemaNode(
                route.RequestType, options, SchemaDirection.Request, InjectReflectedRequestAnnotations);
            var responseSchema = BuildSchemaNode(
                route.ResponseType, options, SchemaDirection.Response, InjectReflectedResponseAnnotations);
            NarrowDecisionAnswers(requestSchema, route, options);

            var method = new JsonObject {
                ["params"] = requestSchema,
                ["result"] = responseSchema
            };
            // The module the operation belongs to (ADR-0162); omitted for an operation under no module.
            if (route.Client?.Module is { } owner) method["module"] = owner;
            if (BuildAliasesNode(route.Aliases) is { } aliases) method["aliases"] = aliases;
            // The HTTP API the operation is a route of as well: others than the application's own client call it there.
            if (httpApis[route.RequestType].FirstOrDefault() is { } httpApi) method["httpApi"] = httpApi;
            // Only emit the flag when set, so the schema stays byte-identical for non-idempotent methods.
            if (route.Idempotent) method["idempotent"] = true;
            if (IsKeyRequired(route.Idempotent, route.RequestType, exportOptions)) method["keyRequired"] = true;
            if (route.MaxRequestBytes is { } maxBytes) method["maxRequestBytes"] = maxBytes;

            // The declared error contract (ADR-0080): code -> kind + optional payload schema, in ordinal code
            // order. Omitted when the operation declares none, so contract-free schemas stay byte-identical.
            if (BuildErrorsNode(route.Errors ?? [], options) is { } errorsNode) method["errors"] = errorsNode;

            // What a client may know before calling: the requirements it can evaluate against its session, whether
            // the operation only reads (an IQuery request), and its [ClientTag] hints. Each member is omitted when
            // empty, so a method without any stays byte-identical.
            if (BuildRequiresNode(route.Client, route.RequestType, valueOptions) is { } requiresNode)
                method["requires"] = requiresNode;
            if (typeof(IQuery).IsAssignableFrom(route.RequestType)) method["readOnly"] = true;
            if (BuildTagsNode(route.Client) is { } tagsNode) method["tags"] = tagsNode;

            // Declared next to the handler (ADR-0100): named request presets and the sort keys of its sort map.
            if (exportOptions?.HandlerTypes?.TryGetValue(route.RequestType, out var handlerType) == true) {
                if (BuildPresetsNode(route, handlerType, requestSchema, valueOptions) is { } presetsNode)
                    method["presets"] = presetsNode;
                if (BuildSortKeysNode(handlerType, out var maxSortLevels, out var sortKeyFamilies) is { } sortKeysNode) {
                    method["sortKeys"] = sortKeysNode;
                    if (maxSortLevels is { } levels) method["maxSortLevels"] = levels;
                    // The families of keys known only at run time (ADR-0122); absent without one, byte-identical.
                    if (sortKeyFamilies is not null) method["sortKeyFamilies"] = sortKeyFamilies;
                }
                // What the method reads (a query) or writes (anything else) for client invalidation (ADR-0124). Only a
                // handler that declares [Reads]/[Writes] exports it; without one the client applies the same default
                // (the name's prefix up to the last dot), so a schema without declarations stays byte-identical.
                if (BuildResourcesNode(route, handlerType) is { } resourcesNode)
                    method["resources"] = resourcesNode;
            }

            methodsObj[route.Name] = method;
        }

        var schema = new JsonObject {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = "Elarion operation schema"
        };
        // The prefix the host mapped the operations at (ADR-0161), the generated client's default URL; absent when the
        // export did not see them mapped, and the client then assumes /rpc.
        if (exportOptions?.Prefix is { } prefix) schema["prefix"] = prefix;
        // An export of one module's operations names the module (ADR-0162).
        if (module is not null) schema["module"] = module;
        // The composed modules that come in a package, with the package (ADR-0315): what they change between two releases
        // is not the application's doing, and the comparison of released contracts reports it by package.
        if (module is null && exportOptions?.ModulePackages is { Count: > 0 } packages) {
            var packagesNode = new JsonObject();
            foreach (var (name, package) in packages.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
                packagesNode[name] = package;
            schema["packages"] = packagesNode;
        }

        schema["methods"] = methodsObj;
        if (BuildEndpointsNode(endpoints, options, valueOptions, exportOptions) is { } endpointsNode)
            schema["endpoints"] = endpointsNode;

        var capabilities = BuildCapabilitiesNode(exportOptions, options);
        if (capabilities is not null) schema["capabilities"] = capabilities;

        var events = BuildEventsNode(exportOptions, options);
        if (events is not null) schema["events"] = events;

        var constants = BuildConstantsNode(exportOptions, valueOptions);
        if (constants is not null) schema["constants"] = constants;

        return schema.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    // The former names (ADR-0315), for the check of released contracts: a client calls the present name.
    private static JsonArray? BuildAliasesNode(IReadOnlyList<string> aliases) {
        return aliases.Count == 0 ? null : [.. aliases.Select(static alias => (JsonNode)alias)];
    }

    // Whether a call without an idempotency key is refused ([Idempotent(KeyRequired)]), read from the handler where the host
    // names it: a client of the last release that sends none has to be told from one that may.
    private static bool IsKeyRequired(bool idempotent, Type requestType, OperationSchemaExportOptions? exportOptions) {
        return idempotent
               && exportOptions?.HandlerTypes?.TryGetValue(requestType, out var handlerType) == true
               && handlerType.GetCustomAttribute<IdempotentAttribute>(inherit: false) is { KeyRequired: true };
    }

    /// <summary>
    /// Builds the <c>endpoints</c> block (ADR-0219): per <c>[HttpEndpoint]</c> operation carried by its route alone, by
    /// its client name, the verb and route it is served at, its params with where each member travels, its answer, and the
    /// members a method has too (errors, requirements, tags). <see langword="null"/> when there is none, which keeps
    /// the schema of a host without such operations byte-identical.
    /// </summary>
    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    [RequiresDynamicCode(SchemaReflectionMessage)]
    private static JsonObject? BuildEndpointsNode(
        IReadOnlyList<HttpEndpointContract> endpoints, JsonSerializerOptions options, JsonSerializerOptions valueOptions,
        OperationSchemaExportOptions? exportOptions) {
        if (endpoints.Count == 0) return null;

        var requestOptions = HttpEndpointSchemas.CreateOptions(options);
        var exported = new Dictionary<string, HttpEndpointContract>(StringComparer.Ordinal);
        var node = new JsonObject();
        foreach (var endpoint in endpoints) {
            if (!exported.TryAdd(endpoint.Name, endpoint)) {
                // One handler mapped twice (a host that maps a module under two prefixes): its first route is the client's.
                if (exported[endpoint.Name].RequestType == endpoint.RequestType) continue;

                throw new InvalidOperationException(
                    $"Cannot export the HTTP endpoint '{endpoint.Name}': the handlers of '{exported[endpoint.Name].RequestType}' "
                    + $"and '{endpoint.RequestType}' both have that name (ELHTTP009). Rename one of the handler classes.");
            }

            var requestSchema = BuildSchemaNode(
                endpoint.RequestType, requestOptions, SchemaDirection.Request, InjectReflectedRequestAnnotations);
            var entry = new JsonObject {
                ["verb"] = endpoint.Verb.ToString().ToUpperInvariant(),
                ["route"] = endpoint.Route,
                ["params"] = requestSchema
            };
            if (!endpoint.RequestIsBody)
                entry["bindings"] = HttpEndpointSchemas.BuildBindings(endpoint, requestSchema, requestOptions);
            // A file, a JSON value, or neither: a success without a body.
            if (endpoint.AnswersFile)
                entry["file"] = true;
            else if (endpoint.ResponseType is { } responseType)
                entry["result"] = BuildSchemaNode(
                    responseType, requestOptions, SchemaDirection.Response, InjectReflectedResponseAnnotations);

            if (endpoint.Client?.Module is { } owner) entry["module"] = owner;
            if (BuildAliasesNode(endpoint.Aliases) is { } aliases) entry["aliases"] = aliases;
            // The HTTP API the route belongs to (ADR-0233): others than the application's own client call it.
            if (endpoint.HttpApi is { } httpApi) entry["httpApi"] = httpApi;
            if (endpoint.Idempotent) entry["idempotent"] = true;
            if (IsKeyRequired(endpoint.Idempotent, endpoint.RequestType, exportOptions)) entry["keyRequired"] = true;
            if (endpoint.MaxRequestBytes is { } maxBytes) entry["maxRequestBytes"] = maxBytes;
            if (BuildErrorsNode(endpoint.Errors, requestOptions) is { } errorsNode) entry["errors"] = errorsNode;
            if (BuildRequiresNode(endpoint.Client, endpoint.RequestType, valueOptions) is { } requiresNode)
                entry["requires"] = requiresNode;
            if (typeof(IQuery).IsAssignableFrom(endpoint.RequestType)) entry["readOnly"] = true;
            if (BuildTagsNode(endpoint.Client) is { } tagsNode) entry["tags"] = tagsNode;
            node[endpoint.Name] = entry;
        }

        return node;
    }

    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    [RequiresDynamicCode(SchemaReflectionMessage)]
    private static JsonSerializerOptions CreateValueOptions(JsonSerializerOptions options) {
        var valueOptions = new JsonSerializerOptions(options);
        valueOptions.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
        return valueOptions;
    }

    /// <summary>
    /// Builds the <c>constants</c> block — per enabled module (camel-cased, as method names are), its
    /// <c>[ClientConstants]</c> members with their values in the canonical JSON form — or <see langword="null"/> when no
    /// module exports any, keeping constant-free schemas byte-identical. Modules and names are in ordinal order.
    /// </summary>
    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    [RequiresDynamicCode(SchemaReflectionMessage)]
    private static JsonObject? BuildConstantsNode(
        OperationSchemaExportOptions? exportOptions, JsonSerializerOptions valueOptions) {
        if (exportOptions?.ClientConstants is not { Count: > 0 } sets) return null;

        var constants = new JsonObject();
        foreach (var group in sets
                     .Where(set => InModule(exportOptions, set.Module))
                     .GroupBy(static set => CamelCase(set.Module), StringComparer.Ordinal)
                     .OrderBy(static group => group.Key, StringComparer.Ordinal)) {
            var module = new JsonObject();
            foreach (var constant in group
                         .SelectMany(static set => set.Constants)
                         .DistinctBy(static constant => constant.Name, StringComparer.Ordinal)
                         .OrderBy(static constant => constant.Name, StringComparer.Ordinal)) {
                object? value;
                try {
                    value = constant.GetValue();
                }
                catch (Exception ex) {
                    throw new InvalidOperationException(
                        $"Cannot export client constant '{constant.Name}' of module '{group.Key}': reading it threw: {ex.Message}",
                        ex);
                }

                module[constant.Name] = JsonSerializer.SerializeToNode(value, constant.Type, valueOptions);
            }

            if (module.Count > 0) constants[group.Key] = module;
        }

        return constants.Count > 0 ? constants : null;
    }

    /// <summary>
    /// Builds a method's <c>presets</c> object — each <see cref="RequestPresetAttribute"/> field of its handler, in
    /// ordinal name order — or <see langword="null"/> when the handler declares none. A preset carries the members a
    /// client must send to make the server see exactly the field's value: every required member, and every other member
    /// whose value differs from what the server assumes when it is left out (an explicit <c>null</c> where that
    /// default is not null). Values are written with the canonical options, so names and enum spellings match calls.
    /// </summary>
    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    [RequiresDynamicCode(SchemaReflectionMessage)]
    private static JsonObject? BuildPresetsNode(
        OperationRoute route, Type handlerType, JsonNode requestSchema, JsonSerializerOptions valueOptions) {
        var fields = handlerType
            .GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Select(static field => (Field: field, Preset: field.GetCustomAttribute<RequestPresetAttribute>()))
            .Where(static pair => pair.Preset is not null)
            .OrderBy(static pair => pair.Preset!.Name, StringComparer.Ordinal)
            .ToList();
        if (fields.Count == 0) return null;

        var required = (requestSchema as JsonObject)?["required"] is JsonArray names
            ? names.Select(static name => name?.GetValue<string>()).OfType<string>().ToHashSet(StringComparer.Ordinal)
            : [];
        var typeInfo = valueOptions.GetTypeInfo(route.RequestType);

        var presets = new JsonObject();
        foreach (var (field, preset) in fields) {
            var value = field.GetValue(null);
            if (value is null || !route.RequestType.IsInstanceOfType(value))
                throw new InvalidOperationException(
                    $"Cannot export request preset '{preset!.Name}' of method '{route.Name}': field '{handlerType}.{field.Name}' "
                    + $"must hold a '{route.RequestType}' value.");

            presets[preset!.Name] = PresetNode(route, preset.Name, value, typeInfo, required);
        }

        return presets;
    }

    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    [RequiresDynamicCode(SchemaReflectionMessage)]
    private static JsonObject PresetNode(
        OperationRoute route, string name, object value, JsonTypeInfo typeInfo, HashSet<string> required) {
        if (JsonSerializer.SerializeToNode(value, typeInfo) is not JsonObject written)
            throw new InvalidOperationException(
                $"Cannot export request preset '{name}' of method '{route.Name}': its request does not serialize as an object.");

        // What the server reads when only the required members are sent: deserialize them alone, so constructor
        // parameter defaults and initializers apply exactly as they do for a call, and write that instance back.
        var defaults = new JsonObject();
        foreach (var member in required)
            if (written.TryGetPropertyValue(member, out var memberValue))
                defaults[member] = memberValue?.DeepClone();
            else
                throw new InvalidOperationException(
                    $"Cannot export request preset '{name}' of method '{route.Name}': it leaves the required member "
                    + $"'{member}' null. Give it a value; a preset is a complete request.");

        JsonObject? assumed;
        try {
            assumed = JsonSerializer.SerializeToNode(defaults.Deserialize(typeInfo), typeInfo) as JsonObject;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) {
            // A request that cannot be built from its required members alone: every written member is the preset.
            assumed = null;
        }

        var node = new JsonObject();
        foreach (var (member, memberValue) in written) {
            if (required.Contains(member)
                || assumed is null
                || !assumed.TryGetPropertyValue(member, out var assumedValue)
                || !JsonNode.DeepEquals(memberValue, assumedValue))
                node[member] = memberValue?.DeepClone();
        }

        // A member the preset leaves null (so it was not written) whose default is not null: the client must send null.
        if (assumed is not null)
            foreach (var (member, assumedValue) in assumed)
                if (assumedValue is not null && !written.ContainsKey(member))
                    node[member] = null;

        return node;
    }

    // The sort maps of both tiers: SortMap<T> over IQueryable and the SQL tier's SqlSortMap<T> (spec 0031), and the
    // SortKeySet both derive from, which owns the keys this export reads.
    private const string SortKeySetTypeName = "Elarion.Paging.SortKeySet";
    private const string SortMapTypeName = "Elarion.Paging.SortMap`1";
    private const string SqlSortMapTypeName = "Elarion.Sql.SqlSortMap`1";

    /// <summary>
    /// Builds a method's <c>sortKeys</c> array from the one sort map static field its handler declares (a
    /// <c>SortMap&lt;T&gt;</c> or a <c>SqlSortMap&lt;T&gt;</c>) — each key in declaration order with the direction a bare
    /// key applies and, on the default key, <c>default: true</c> — or <see langword="null"/> when the handler declares
    /// none or more than one (the generator warns, ELRPC012). <paramref name="maxLevels"/> is the map's
    /// <c>MaxLevels</c>: how many keys one sort may combine. <paramref name="keyFamilies"/> is the map's
    /// <c>KeyFamilies</c> as <c>{ "prefix", "direction" }</c> in declaration order, or <see langword="null"/> when it
    /// declares none.
    /// </summary>
    /// <remarks>
    /// The map is read by reflection because this build-time export references no paging package; the shape read
    /// (<c>Keys</c> with <c>Key</c>, <c>Direction</c>, <c>IsDefault</c>, <c>KeyFamilies</c> with <c>Prefix</c> and
    /// <c>Direction</c>, and <c>MaxLevels</c>) is <c>SortKeySet</c>'s.
    /// </remarks>
    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    private static JsonArray? BuildSortKeysNode(Type handlerType, out int? maxLevels, out JsonArray? keyFamilies) {
        maxLevels = null;
        keyFamilies = null;
        var maps = handlerType
            .GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Where(static field => IsSortMap(field.FieldType))
            .ToList();
        if (maps is not [var map] || map.GetValue(null) is not { } sortMap) return null;

        if (sortMap.GetType().GetProperty("Keys")?.GetValue(sortMap) is not System.Collections.IEnumerable keys)
            return null;
        if (sortMap.GetType().GetProperty("MaxLevels")?.GetValue(sortMap) is int levels) maxLevels = levels;

        var array = new JsonArray();
        foreach (var key in keys) {
            var type = key.GetType();
            var entry = new JsonObject {
                ["key"] = (string?)type.GetProperty("Key")?.GetValue(key),
                ["direction"] = type.GetProperty("Direction")?.GetValue(key)?.ToString() == "Descending"
                    ? "descending"
                    : "ascending"
            };
            if (type.GetProperty("IsDefault")?.GetValue(key) is true) entry["default"] = true;
            array.Add((JsonNode)entry);
        }

        if (sortMap.GetType().GetProperty("KeyFamilies")?.GetValue(sortMap) is System.Collections.IEnumerable families) {
            var familiesArray = new JsonArray();
            foreach (var family in families) {
                var type = family.GetType();
                familiesArray.Add((JsonNode)new JsonObject {
                    ["prefix"] = (string?)type.GetProperty("Prefix")?.GetValue(family),
                    ["direction"] = type.GetProperty("Direction")?.GetValue(family)?.ToString() == "Descending"
                        ? "descending"
                        : "ascending"
                });
            }

            if (familiesArray.Count > 0) keyFamilies = familiesArray;
        }

        return array.Count > 0 ? array : null;
    }

    private static bool IsSortMap(Type type) {
        for (var current = type; current is not null; current = current.BaseType) {
            if (current.FullName == SortKeySetTypeName) return true;

            if (current.IsGenericType
                && current.GetGenericTypeDefinition().FullName is SortMapTypeName or SqlSortMapTypeName)
                return true;
        }

        return false;
    }

    // A module name as a method-name prefix ("Billing" -> "billing"); RpcMethodEmission.CamelCaseModule's counterpart.
    private static string CamelCase(string name) {
        return name.Length > 0 && char.IsUpper(name[0]) ? char.ToLowerInvariant(name[0]) + name[1..] : name;
    }

    /// <summary>
    /// Builds a method's <c>errors</c> object — each declared error code with its <c>kind</c> (the kind's default
    /// code, e.g. <c>not_found</c>) and, when the error carries a typed payload, its <c>data</c> schema — or
    /// <see langword="null"/> when the method declares none.
    /// </summary>
    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    [RequiresDynamicCode(SchemaReflectionMessage)]
    private static JsonObject? BuildErrorsNode(IReadOnlyList<ErrorContract> errors, JsonSerializerOptions options) {
        if (errors.Count == 0) return null;

        var node = new JsonObject();
        foreach (var error in errors.OrderBy(static e => e.Code, StringComparer.Ordinal)) {
            var entry = new JsonObject { ["kind"] = ErrorCodes.ForKind(error.Kind) };
            if (error.DataType is { } dataType)
                entry["data"] = BuildSchemaNode(dataType, options, SchemaDirection.Response, InjectReflectedResponseAnnotations);

            // A declared decision (ADR-0101): the options the caller picks from, and whether it answers per item.
            if (error.Decision is { } decision) {
                // Declaration order, not sorted: the options read as the dialog offers them.
                var decisionNode = new JsonObject {
                    ["options"] = new JsonArray(decision.Options.Select(static o => (JsonNode?)JsonValue.Create(o)).ToArray())
                };
                if (decision.PerItem) decisionNode["perItem"] = true;
                entry["decision"] = decisionNode;
            }

            node[error.Code] = entry;
        }

        return node;
    }

    /// <summary>
    /// Narrows the items of the request's <see cref="IDecidingRequest.Decisions"/> member to the decisions the method
    /// declares (ADR-0101), so the schema states which answers the request takes: per declared code, in ordinal order,
    /// an answer whose <c>code</c> is that code, whose <c>option</c> is one of its options (optional for a
    /// confirmation, where it defaults to <c>confirm</c>), and which names its <c>item</c> for a per-item decision. One
    /// decision is that answer object, several are an <c>anyOf</c> of them. A method that declares no decision, or a
    /// request without the member, keeps the member's schema as the serializer exports it.
    /// </summary>
    /// <remarks>
    /// The schema describes the answers that count; the server still reads an undeclared one as no answer and asks
    /// again, so no pre-handler check depends on it.
    /// </remarks>
    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    [RequiresDynamicCode(SchemaReflectionMessage)]
    private static void NarrowDecisionAnswers(JsonNode requestSchema, OperationRoute route, JsonSerializerOptions options) {
        if (route.Errors is not { Count: > 0 } errors || !typeof(IDecidingRequest).IsAssignableFrom(route.RequestType))
            return;

        var decisions = errors
            .Where(static error => error.Decision is not null)
            .OrderBy(static error => error.Code, StringComparer.Ordinal)
            .ToList();
        if (decisions.Count == 0) return;

        // Wire names come from the serializer's contract, so a naming policy or [JsonPropertyName] is honored.
        if (WireName(options.GetTypeInfo(route.RequestType), nameof(IDecidingRequest.Decisions)) is not { } member
            || requestSchema is not JsonObject request
            || request["properties"]?[member] is not JsonObject property)
            return;

        var answer = options.GetTypeInfo(typeof(DecisionAnswer));
        var code = WireName(answer, nameof(DecisionAnswer.Code)) ?? "code";
        var item = WireName(answer, nameof(DecisionAnswer.Item)) ?? "item";
        var option = WireName(answer, nameof(DecisionAnswer.Option)) ?? "option";

        var cases = new List<JsonNode>(decisions.Count);
        foreach (var error in decisions) {
            var decision = error.Decision!;
            var properties = new JsonObject { [code] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(error.Code) } };
            var required = new List<string> { code };
            if (decision.PerItem) {
                properties[item] = new JsonObject { ["type"] = "string" };
                required.Add(item);
            }

            // Declaration order, as the errors node lists the options.
            properties[option] = new JsonObject {
                ["type"] = "string",
                ["enum"] = new JsonArray(decision.Options.Select(static o => (JsonNode?)JsonValue.Create(o)).ToArray())
            };
            if (decision.Options is not [DecisionAnswer.Confirm]) required.Add(option);

            cases.Add(new JsonObject {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray(required.Select(static name => (JsonNode?)JsonValue.Create(name)).ToArray())
            });
        }

        property["items"] = cases.Count == 1 ? cases[0] : new JsonObject { ["anyOf"] = new JsonArray([.. cases]) };
    }

    // The JSON name of the member declared as clrName, or null when the contract does not serialize it.
    private static string? WireName(JsonTypeInfo typeInfo, string clrName) {
        return typeInfo.Properties.FirstOrDefault(p => p.AttributeProvider is MemberInfo member && member.Name == clrName)?.Name;
    }

    /// <summary>
    /// Builds a method's <c>requires</c> object — <c>anonymous</c>, or <c>authenticated</c> with the
    /// <c>permissions</c>, <c>anyOfPermissions</c>, <c>roles</c> and <c>memberPermissions</c> a client can check and <c>serverChecks</c> for what
    /// only the server can — or <see langword="null"/> when the operation declares nothing a client could act on.
    /// </summary>
    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    [RequiresDynamicCode(SchemaReflectionMessage)]
    private static JsonObject? BuildRequiresNode(
        OperationClientMetadata? client, Type requestType, JsonSerializerOptions options) {
        if (client is null) return null;
        if (client.AllowAnonymous) return new JsonObject { ["anonymous"] = true };

        var node = new JsonObject();
        if (client.RequiresAuthentication) node["authenticated"] = true;
        if (client.Permissions.Count > 0) node["permissions"] = StringArray(client.Permissions);
        if (client.AnyOfPermissions.Count > 0)
            // The order is kept: the permission the declaration names comes first, and a refusal names that one.
            node["anyOfPermissions"] = new JsonArray([
                .. client.AnyOfPermissions.Select(static permissions =>
                    new JsonArray([.. permissions.Distinct(StringComparer.Ordinal).Select(static p => (JsonNode?)JsonValue.Create(p))]))
            ]);
        if (client.Roles.Count > 0) node["roles"] = StringArray(client.Roles);

        var serverChecks = client.HasServerChecks;
        if (client.MemberPermissions.Count > 0) {
            var entries = new JsonArray();
            foreach (var permission in client.MemberPermissions)
                if (BuildMemberPermissionNode(permission, requestType, options) is { } entry)
                    entries.Add(entry);
                else
                    // A member the wire does not carry cannot be read from a call's params: only the server decides.
                    serverChecks = true;

            if (entries.Count > 0) node["memberPermissions"] = entries;
        }

        if (serverChecks) node["serverChecks"] = true;
        return node.Count > 0 ? node : null;
    }

    /// <summary>
    /// One <c>memberPermissions</c> entry (ADR-0121): the member's wire path (one string per segment, so a name holding a
    /// dot stays unambiguous), each enum value's wire form mapped to its permission in ordinal order, and <c>anyOf</c>.
    /// The wire names come from the serializer options, exactly as a call's params are written; <see langword="null"/>
    /// when a segment is not serialized or the member is not an enum.
    /// </summary>
    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    [RequiresDynamicCode(SchemaReflectionMessage)]
    private static JsonObject? BuildMemberPermissionNode(
        ClientMemberPermission permission, Type requestType, JsonSerializerOptions options) {
        var path = new JsonArray();
        var type = requestType;
        foreach (var segment in permission.Member.Split('.')) {
            type = Nullable.GetUnderlyingType(type) ?? type;
            // A [JsonIgnore]d member stays in the contract with neither accessor: the wire does not carry it.
            var property = options.GetTypeInfo(type).Properties
                .FirstOrDefault(p => p.AttributeProvider is MemberInfo member && member.Name == segment);
            if (property is null || (property.Get is null && property.Set is null)) return null;

            path.Add((JsonNode?)JsonValue.Create(property.Name));
            type = property.PropertyType;
        }

        var enumType = Nullable.GetUnderlyingType(type) ?? type;
        if (!enumType.IsEnum) return null;

        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, required) in permission.Permissions) {
            if (!Enum.TryParse(enumType, name, false, out var value)) return null;

            var wire = JsonSerializer.SerializeToNode(value, enumType, options);
            var key = wire is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : wire?.ToJsonString();
            if (key is null) return null;

            values.TryAdd(key, required);
        }

        var map = new JsonObject();
        foreach (var (key, required) in values) map[key] = required;

        var entry = new JsonObject { ["member"] = path, ["permissions"] = map };
        if (permission.AnyOf.Count > 0) entry["anyOf"] = StringArray(permission.AnyOf);
        return entry;
    }

    /// <summary>Builds a method's <c>tags</c> object in ordinal key order, or <see langword="null"/> when it has none.</summary>
    private static JsonArray? BuildResourcesNode(OperationRoute route, Type handlerType) {
        var isQuery = typeof(IQuery).IsAssignableFrom(route.RequestType);
        var (declared, includeNameResource) = isQuery
            ? handlerType.GetCustomAttribute<ReadsAttribute>(false) is { } reads
                ? (reads.Resources, reads.IncludeNameResource)
                : (null, true)
            : handlerType.GetCustomAttribute<WritesAttribute>(false) is { } writes
                ? (writes.Resources, writes.IncludeNameResource)
                : (null, true);
        if (declared is null)
            return null;

        var resources = new SortedSet<string>(StringComparer.Ordinal);
        var dot = route.Name.LastIndexOf('.');
        if (includeNameResource && dot > 0)
            resources.Add(route.Name[..dot]);
        foreach (var resource in declared)
            if (!string.IsNullOrEmpty(resource))
                resources.Add(resource);

        var node = new JsonArray();
        foreach (var resource in resources)
            node.Add((JsonNode)JsonValue.Create(resource));
        return node;
    }

    private static JsonObject? BuildTagsNode(OperationClientMetadata? client) {
        if (client is not { Tags.Count: > 0 }) return null;

        var node = new JsonObject();
        foreach (var (key, value) in client.Tags.OrderBy(static tag => tag.Key, StringComparer.Ordinal))
            node[key] = value;

        return node;
    }

    private static JsonArray StringArray(IEnumerable<string> values) {
        return new JsonArray(values
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static value => value, StringComparer.Ordinal)
            .Select(static value => (JsonNode?)JsonValue.Create(value))
            .ToArray());
    }

    /// <summary>
    /// Builds the <c>events</c> block — each declared client-event topic with its payload schema (ADR-0043),
    /// in deterministic ordinal topic order — or <see langword="null"/> when no topics were supplied, keeping
    /// event-free schemas byte-identical. One module's schema holds the topics that module owns
    /// (<see cref="ClientEventTopicManifestEntry.Module"/>), whatever their names; a topic registered without a module
    /// appears only in the whole schema.
    /// </summary>
    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    [RequiresDynamicCode(SchemaReflectionMessage)]
    private static JsonObject? BuildEventsNode(
        OperationSchemaExportOptions? exportOptions, JsonSerializerOptions options) {
        if (exportOptions?.ClientEventTopics is not { Topics.Count: > 0 } manifest) return null;

        var topics = manifest.Topics
            .Where(t => exportOptions.Module is not { } module || string.Equals(t.Module, module, StringComparison.Ordinal))
            .OrderBy(static t => t.Name, StringComparer.Ordinal)
            .ToList();
        if (topics.Count == 0) return null;

        var events = new JsonObject();
        foreach (var topic in topics) {
            var entry = new JsonObject {
                ["payload"] = BuildSchemaNode(
                    topic.EventType, options, SchemaDirection.Response, InjectReflectedResponseAnnotations)
            };
            if (topic.Module is { } owner) entry["module"] = owner;
            // What a subscriber must hold: a page that no longer may subscribe loses its whole stream (ADR-0315).
            if (BuildTopicRequiresNode(topic.Requirements) is { } requiresNode) entry["requires"] = requiresNode;
            events[topic.Name] = entry;
        }

        return events;
    }

    private static JsonObject? BuildTopicRequiresNode(AuthorizationRequirements? declared) {
        if (declared is not { } requirements) return null;
        if (requirements.AllowAnonymous) return new JsonObject { ["anonymous"] = true };

        var node = new JsonObject();
        if (requirements.RequireAuthenticated) node["authenticated"] = true;
        var single = requirements.Permissions.Where(static p => p.AnyOf.Count == 0).Select(static p => p.Permission).ToList();
        if (single.Count > 0) node["permissions"] = StringArray(single);
        var alternatives = requirements.Permissions.Where(static p => p.AnyOf.Count > 0).ToList();
        if (alternatives.Count > 0)
            node["anyOfPermissions"] = new JsonArray([
                .. alternatives.Select(static requirement => new JsonArray([
                    .. requirement.AnyOf.Prepend(requirement.Permission).Distinct(StringComparer.Ordinal)
                        .Select(static p => (JsonNode?)JsonValue.Create(p))
                ]))
            ]);
        if (requirements.Roles.Count > 0) node["roles"] = StringArray(requirements.Roles);
        if (requirements.Policies.Count > 0 || requirements.Claims.Count > 0) node["serverChecks"] = true;

        return node.Count > 0 ? node : null;
    }

    /// <summary>
    /// Builds the <c>capabilities</c> vocabulary block — module names with their client-exposed feature flags
    /// (enabled modules only, matching the method gating), the structured permission catalog, the role names and the sections
    /// of the capability snapshot —
    /// or <see langword="null"/> when nothing was supplied, keeping vocabulary-free schemas byte-identical. All
    /// collections are emitted in a deterministic ordinal order.
    /// </summary>
    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    [RequiresDynamicCode(SchemaReflectionMessage)]
    private static JsonObject? BuildCapabilitiesNode(
        OperationSchemaExportOptions? exportOptions, JsonSerializerOptions options) {
        if (exportOptions is null) return null;

        var capabilities = new JsonObject();

        if (exportOptions.ClientCapabilities is { Modules.Count: > 0 } manifest) {
            var modules = new JsonObject();
            foreach (var module in manifest.Modules
                         .Where(static m => m.Enabled)
                         .Where(m => InModule(exportOptions, m.Name))
                         .OrderBy(static m => m.Name, StringComparer.Ordinal)) {
                var features = new JsonArray();
                var exposed = (exportOptions.FeatureFlags?.All ?? [])
                    .Where(f => f.ExposeToClient && string.Equals(f.Module, module.Name, StringComparison.Ordinal))
                    .Select(static f => f.Name)
                    .OrderBy(static name => name, StringComparer.Ordinal);
                foreach (var feature in exposed)
                    features.Add((JsonNode?)JsonValue.Create(feature));

                modules[module.Name] = new JsonObject { ["features"] = features };
            }

            if (modules.Count > 0) capabilities["modules"] = modules;
        }

        if (exportOptions.PermissionCatalog is { } catalog) {
            if (catalog.Modules.Count > 0) {
                // Structured entries (not just the composed string) so client generators can nest by resource/verb
                // without re-parsing the composed value, whose parts are free-form strings.
                var permissions = new JsonArray();
                foreach (var entry in catalog.Modules
                             .Where(m => InModule(exportOptions, m.Module))
                             .SelectMany(static m => m.Permissions)
                             .DistinctBy(static e => e.Permission)
                             .OrderBy(static e => e.Permission, StringComparer.Ordinal))
                    permissions.Add((JsonNode)new JsonObject {
                        ["permission"] = entry.Permission,
                        ["resource"] = entry.Resource,
                        ["verb"] = entry.Verb
                    });

                if (permissions.Count > 0) capabilities["permissions"] = permissions;
            }

            // One module's roles are the ones its handlers require; the host's catalog lists them all.
            var declaredRoles = exportOptions.Module is null
                ? catalog.Roles
                : catalog.Modules.Where(m => InModule(exportOptions, m.Module)).SelectMany(static m => m.Roles)
                    .Distinct(StringComparer.Ordinal).ToList();
            if (declaredRoles.Count > 0) {
                var roles = new JsonArray();
                foreach (var role in declaredRoles.OrderBy(static r => r, StringComparer.Ordinal))
                    roles.Add((JsonNode?)JsonValue.Create(role));

                capabilities["roles"] = roles;
            }

            // The sets are part of a module's public contract (ADR-0217): listing them in the schema makes a version that
            // widens one show as a diff. The client vocabulary ignores them, since code checks permissions, not sets.
            var sets = new JsonArray();
            foreach (var set in catalog.Modules
                         .Where(m => InModule(exportOptions, m.Module))
                         .SelectMany(static m => m.PermissionSets)
                         .OrderBy(static set => set.Id, StringComparer.Ordinal)) {
                var node = new JsonObject {
                    ["id"] = set.Id, ["module"] = set.Module, ["name"] = set.Name, ["label"] = set.Label
                };
                if (set.Description is { } description) node["description"] = description;
                node["permissions"] = StringArray(set.Permissions);
                sets.Add((JsonNode)node);
            }

            if (sets.Count > 0) capabilities["permissionSets"] = sets;
        }

        if (exportOptions is { Module: null, SnapshotSections: { Count: > 0 } declared }) {
            var sections = new JsonObject();
            foreach (var section in declared.OrderBy(static s => s.Name, StringComparer.Ordinal))
                sections.Add(section.Name, BuildSchemaNode(
                    section.PayloadType, options, SchemaDirection.Response, InjectReflectedResponseAnnotations));

            capabilities["sections"] = sections;
        }

        return capabilities.Count > 0 ? capabilities : null;
    }

    // Whether a vocabulary entry of module <paramref name="module"/> belongs in the export: all of them, or only that
    // module's when the export is filtered to one (ADR-0162).
    private static bool InModule(OperationSchemaExportOptions? exportOptions, string module) {
        return exportOptions?.Module is not { } filter || string.Equals(filter, module, StringComparison.Ordinal);
    }

    /// <summary>
    /// .NET's schema exporter emits <c>["string","number"]</c> or <c>["string","integer"]</c>
    /// with a regex pattern for <c>decimal</c> and <c>int</c> types to indicate they can be
    /// read from either format. Since the API serialises all numerics as JSON numbers, this
    /// normalises those union types back to the plain numeric type (preserving nullability).
    /// </summary>
    /// <summary>
    /// Builds a JSON Schema node for <paramref name="type"/> using the shared exporter configuration
    /// (null-oblivious-as-non-nullable + numeric normalization), optionally composing an additional transform
    /// such as description injection. Single source of truth shared by the full schema export and the MCP
    /// input-schema builder, so the two cannot drift on null-handling or normalization.
    /// </summary>
    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    [RequiresDynamicCode(SchemaReflectionMessage)]
    internal static JsonNode BuildSchemaNode(
        Type type,
        JsonSerializerOptions options,
        SchemaDirection direction,
        Func<JsonSchemaExporterContext, JsonNode, JsonNode>? extraTransform = null) {
        return BuildSchemaNode(options.GetTypeInfo(type), direction, extraTransform);
    }

    /// <summary>
    /// Builds the JSON Schema node of <paramref name="typeInfo"/>, as <see cref="BuildSchemaNode(Type, JsonSerializerOptions, SchemaDirection, Func{JsonSchemaExporterContext, JsonNode, JsonNode}?)"/>
    /// does, from metadata the caller already resolved. It reflects over nothing the metadata does not root: member
    /// attributes come through the metadata's attribute providers, and a request member's initializer from Elarion's
    /// generated metadata (ADR-0184), so it is trimming- and AOT-safe over generated metadata. Metadata of another
    /// resolver says nothing about initializers; there an initializer is observed on a constructed instance where
    /// dynamic code runs, and not at all under Native AOT.
    /// </summary>
    internal static JsonNode BuildSchemaNode(
        JsonTypeInfo typeInfo,
        SchemaDirection direction,
        Func<JsonSchemaExporterContext, JsonNode, JsonNode>? extraTransform = null) {
        var referenced = new List<ReferencedMember>();
        var probes = new Dictionary<JsonTypeInfo, object?>(ReferenceEqualityComparer.Instance);
        var exporterOptions = new JsonSchemaExporterOptions {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = (ctx, schema) => {
                var node = ApplyRequiredness(
                    ctx, NormalizeNumericType(ctx, MapUploadPayload(ctx, MapFilePayload(ctx, schema), direction)), direction,
                    referenced, probes);
                return extraTransform is null ? node : extraTransform(ctx, node);
            }
        };

        if (direction == SchemaDirection.Response && typeInfo.Options.DefaultIgnoreCondition == JsonIgnoreCondition.WhenWritingDefault)
            throw new InvalidOperationException(
                "Cannot export a response schema: the serializer options use DefaultIgnoreCondition = " +
                "WhenWritingDefault, which omits non-nullable members holding their default value while the " +
                "schema marks them required. Use WhenWritingNull (the Elarion default) or Never.");

        var root = typeInfo.GetJsonSchemaAsNode(exporterOptions);
        foreach (var member in referenced) member.Settle(root);

        return root;
    }

    /// <summary>
    /// A member whose schema the exporter wrote as a <c>$ref</c> to an earlier node: the same member reached again (a
    /// type nested twice in one graph, or a recursive one). The reference carries no <c>type</c> of its own, so whether
    /// the member admits <c>null</c> is read from the node it points to once the document is whole; until then it is
    /// listed as required. Only members whose requiredness depends on their nullability are recorded.
    /// </summary>
    private sealed record ReferencedMember(
        JsonObject Owner,
        JsonPropertyInfo Property,
        string Pointer,
        SchemaDirection Direction,
        bool RequiredWhenNullable) {
        public void Settle(JsonNode root) {
            var target = Resolve(root, Pointer);
            if (target is null) return;

            // Required when non-nullable, as listed; a nullable member only when [PresenceRequired] keeps it.
            if (!AllowsNull(target, Property, Direction) || RequiredWhenNullable) return;

            if (Owner["required"] is not JsonArray required) return;

            Drop(required);
            if (required.Count == 0) Owner.Remove("required");
            if (Owner[ReaderFillsKeyword] is not JsonArray filled) return;

            Drop(filled);
            if (filled.Count == 0) Owner.Remove(ReaderFillsKeyword);
        }

        private void Drop(JsonArray names) {
            foreach (var name in names.ToList())
                if (name is JsonValue value && value.TryGetValue<string>(out var text) && text == Property.Name)
                    names.Remove(name);
        }

        // A local JSON Pointer ("#/properties/a/items") into the exported document, following references it reaches.
        private static JsonNode? Resolve(JsonNode root, string pointer) {
            for (var hops = 0; hops < 32 && pointer.StartsWith('#'); hops++) {
                var current = root;
                foreach (var segment in pointer.Length > 1 ? pointer[2..].Split('/') : []) {
                    var name = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                    current = current switch {
                        JsonObject obj => obj[name],
                        JsonArray array when int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var i)
                                             && i < array.Count => array[i],
                        _ => null
                    };
                    if (current is null) return null;
                }

                if (current is not JsonObject { } node || node["$ref"] is not JsonValue next
                                                     || !next.TryGetValue<string>(out var nextPointer))
                    return current;

                pointer = nextPointer;
            }

            return null;
        }
    }

    // The pointer of a node the exporter wrote as a reference, or null for an inline node.
    private static string? ReferencePointer(JsonNode? node) {
        return node is JsonObject obj && obj["$ref"] is JsonValue value && value.TryGetValue<string>(out var pointer)
            ? pointer
            : null;
    }

    /// <summary>
    /// The single requiredness rule of the wire contract (ADR-0082), applied to every object node: a non-nullable
    /// property is <c>required</c>; a nullable property is optional. For <see cref="SchemaDirection.Request"/>
    /// types a non-nullable property that has a default value — a constructor parameter default, or an initializer
    /// that yields a non-default value — is also optional to send. This replaces the serializer's own
    /// <c>required</c> list (C# <c>required</c> / <c>[JsonRequired]</c>), so nullability is the one source of truth
    /// in both directions.
    /// </summary>
    private static JsonNode ApplyRequiredness(
        JsonSchemaExporterContext ctx, JsonNode schema, SchemaDirection direction, List<ReferencedMember> referenced,
        Dictionary<JsonTypeInfo, object?> probes) {
        if (ctx.TypeInfo.Kind != JsonTypeInfoKind.Object
            || schema is not JsonObject obj
            || obj["properties"] is not JsonObject properties)
            return schema;

        obj.Remove("required");

        var required = new JsonArray();
        // A case of a polymorphic record ([JsonPolymorphic], ADR-0122) carries the type discriminator as a constant. It
        // is no member of the case's metadata, but the serializer always writes it and needs it to read the case, so it
        // stays required: a client tells the cases apart by it.
        if (ctx.BaseTypeInfo?.PolymorphismOptions?.TypeDiscriminatorPropertyName is { } discriminator
            && properties.ContainsKey(discriminator))
            required.Add((JsonNode?)JsonValue.Create(discriminator));

        var typeMarked = direction == SchemaDirection.Request
                         && ctx.TypeInfo.Type.IsDefined(typeof(PresenceRequiredAttribute), inherit: false);
        foreach (var property in ctx.TypeInfo.Properties) {
            if (!properties.TryGetPropertyValue(property.Name, out var propertySchema)) continue;

            // [PresenceRequired] (ADR-0129): a nullable request member System.Text.Json requires (a constructor
            // parameter without a default, a required or [JsonRequired] member) must be sent, null or not.
            var requiredWhenNullable = direction == SchemaDirection.Request && property.IsRequired
                                                                            && (typeMarked || IsPresenceRequired(property));

            // The same member reached again is a reference to its first schema, which the first occurrence already
            // checked; its nullability is that node's, settled once the document is whole.
            if (ReferencePointer(propertySchema) is { } pointer) {
                var requiredWhenNonNullable = RequiredWhenNonNullable(property);
                if (requiredWhenNonNullable)
                    required.Add((JsonNode?)JsonValue.Create(property.Name));
                if (requiredWhenNonNullable != requiredWhenNullable)
                    referenced.Add(new ReferencedMember(obj, property, pointer, direction, requiredWhenNullable));

                continue;
            }

            if (direction == SchemaDirection.Response)
                RejectConditionalWrite(ctx.TypeInfo.Type, property, propertySchema, options: ctx.TypeInfo.Options);

            if (AllowsNull(propertySchema, property, direction)
                    ? requiredWhenNullable
                    : RequiredWhenNonNullable(property))
                required.Add((JsonNode?)JsonValue.Create(property.Name));
        }

        if (required.Count > 0) obj["required"] = required;

        return schema;

        // A non-nullable member is required, unless a request member has a default.
        bool RequiredWhenNonNullable(JsonPropertyInfo property) {
            return direction != SchemaDirection.Request || !HasDefaultValue(ctx.TypeInfo, property, probes);
        }
    }

    // The member-level form of [PresenceRequired], as the canonical options' WireRequiredness modifier reads it: on the
    // property or field, or on the constructor parameter it binds to.
    private static bool IsPresenceRequired(JsonPropertyInfo property) {
        return property.AttributeProvider?.IsDefined(typeof(PresenceRequiredAttribute), inherit: false) == true
               || property.AssociatedParameter?.AttributeProvider?.IsDefined(typeof(PresenceRequiredAttribute), false)
               == true;
    }

    private static bool AllowsNull(JsonNode? propertySchema, JsonPropertyInfo property, SchemaDirection direction) {
        switch (propertySchema) {
            case JsonObject node when node.Count == 0:
            case JsonValue:
                // An unconstrained schema ({} / true) says nothing about null; fall back to the CLR annotation.
                return direction == SchemaDirection.Request ? property.IsSetNullable : property.IsGetNullable;
            case JsonObject node:
                // A nullable enum under a string-enum converter is exported as a bare value list with no "type"
                // keyword ({"enum":["A","B",null]}), so null membership must be read from the enum itself.
                return TypeUnionContainsNull(node["type"])
                       || EnumContainsNull(node["enum"])
                       || AnyOfContainsNull(node["anyOf"])
                       || AnyOfContainsNull(node["oneOf"]);
            default:
                return false;
        }
    }

    private static bool TypeUnionContainsNull(JsonNode? type) {
        return type switch {
            JsonValue single => single.TryGetValue<string>(out var name) && name == "null",
            JsonArray union => union.Any(static item =>
                item is JsonValue value && value.TryGetValue<string>(out var name) && name == "null"),
            _ => false
        };
    }

    private static bool EnumContainsNull(JsonNode? values) {
        return values is JsonArray array && array.Any(static item => item is null);
    }

    private static bool AnyOfContainsNull(JsonNode? alternatives) {
        return alternatives is JsonArray array
               && array.Any(static item => item is JsonObject node
                                           && (TypeUnionContainsNull(node["type"]) || EnumContainsNull(node["enum"])));
    }

    /// <summary>
    /// Whether a non-nullable request member may be left out because the server supplies a value: a constructor parameter
    /// default, or an initializer observed on a constructed instance. A member System.Text.Json itself requires (a C#
    /// <c>required</c> member, <c>[JsonRequired]</c>) has none on the wire, whatever its declaration initializes it to.
    /// </summary>
    private static bool HasDefaultValue(
        JsonTypeInfo typeInfo, JsonPropertyInfo property, Dictionary<JsonTypeInfo, object?> probes) {
        if (property.IsRequired) return false;

        // A constructor parameter binds the member; a member initializer (a required member set in the creator's object
        // initializer) has no default of its own.
        if (property.AssociatedParameter is { } parameter)
            return parameter is { HasDefaultValue: true, IsMemberInitializer: false };

        // Elarion's generated metadata knows the declaration (ADR-0184): an initializer is a default, also one equal to
        // the CLR default (= false, = Kind.First).
        if (typeInfo.OriginatingResolver is IJsonMemberInitializers initializers
            && property.AttributeProvider is MemberInfo member
            && initializers.HasInitializer(typeInfo.Type, member.Name))
            return true;

        // Observing an instance needs dynamic code; under Native AOT only generated metadata (above) tells.
        return RuntimeFeature.IsDynamicCodeSupported && HoldsInitializedValue(typeInfo, property, probes);
    }

    // Whether a constructed instance of the type holds a value other than the CLR default in the member.
    [RequiresDynamicCode(SchemaReflectionMessage)]
    private static bool HoldsInitializedValue(JsonTypeInfo typeInfo, JsonPropertyInfo property,
        Dictionary<JsonTypeInfo, object?> probes) {

        // Otherwise an initializer is only observable on an instance: construct one once per type and compare the
        // member with the CLR default. An initializer that equals the CLR default (= 0, = false) is indistinguishable
        // from none there — declare the member nullable or give it a non-default value.
        if (property.Get is null) return false;

        if (!probes.TryGetValue(typeInfo, out var probe))
            probes[typeInfo] = probe = Construct(typeInfo);

        if (probe is null) return false;

        try {
            var value = property.Get(probe);
            return value is not null
                   && !(property.PropertyType.IsValueType && value.Equals(ValueTypeDefault(property.PropertyType)));
        }
        catch (Exception) {
            return false;
        }
    }

    /// <summary>
    /// Constructs an instance of a request type to observe its initializers, or <see langword="null"/> when it cannot be
    /// built. Metadata with a parameterless creator uses it. A type the serializer builds through a parameterized creator
    /// — a positional record, or a type with <c>required</c> members, whose metadata has no parameterless creator — is
    /// built through its constructor with each parameter's default value (the CLR default where it declares none);
    /// <c>required</c> only binds the compiler, so the initializers run as they do for a call.
    /// </summary>
    [RequiresDynamicCode(SchemaReflectionMessage)]
    private static object? Construct(JsonTypeInfo typeInfo) {
        try {
            if (typeInfo.CreateObject is { } create) return create();

            if (typeInfo.ConstructorAttributeProvider is not ConstructorInfo { IsStatic: false } constructor
                || constructor.DeclaringType is not { IsAbstract: false })
                return null;

            var arguments = constructor.GetParameters().Select(static parameter => parameter.HasDefaultValue
                    ? DefaultArgument(parameter)
                    : ClrDefault(parameter.ParameterType))
                .ToArray();
            return constructor.Invoke(arguments);
        }
        catch (Exception) {
            return null;
        }

        // A parameter's declared default; an enum default is stored as its underlying value, and a value type declared
        // "= default" has none stored.
        static object? DefaultArgument(ParameterInfo parameter) {
            var type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
            return parameter.DefaultValue switch {
                null => Nullable.GetUnderlyingType(parameter.ParameterType) is null ? ClrDefault(parameter.ParameterType) : null,
                var value when type.IsEnum && value.GetType() != type => Enum.ToObject(type, value),
                var value => value
            };
        }

        static object? ClrDefault(Type type) {
            return type.IsValueType && Nullable.GetUnderlyingType(type) is null
                ? ValueTypeDefault(type)
                : null;
        }
    }

    // The CLR default of a value type: its zeroed instance, which needs no constructor, so trimming cannot remove what
    // creating it takes.
    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "A value type's zeroed instance is created without running or keeping a constructor.")]
    private static object ValueTypeDefault(Type valueType) {
        return RuntimeHelpers.GetUninitializedObject(valueType);
    }

    /// <summary>
    /// A response member that the serializer may omit is an optional member, but the wire contract marks every
    /// non-nullable member required (ADR-0082) — so a conditional write on a non-nullable member is a contract
    /// violation, reported here for types the compile-time check cannot see (client events, custom contexts).
    /// </summary>
    private static void RejectConditionalWrite(
        Type declaringType, JsonPropertyInfo property, JsonNode? propertySchema, JsonSerializerOptions options) {
        if (AllowsNull(propertySchema, property, SchemaDirection.Response)) return;

        if (property.AttributeProvider?.GetCustomAttributes(typeof(JsonIgnoreAttribute), true)
                is not [JsonIgnoreAttribute { Condition: var condition }, ..])
            return;

        if (condition == JsonIgnoreCondition.WhenWritingDefault
            || (condition == JsonIgnoreCondition.WhenWritingNull && !property.PropertyType.IsValueType))
            throw new InvalidOperationException(
                $"Cannot export the schema of '{declaringType}': member '{property.Name}' is non-nullable but is " +
                $"annotated [JsonIgnore(Condition = {condition})]. Non-nullable members are required on the wire, " +
                "so the serializer must always write them. Make the member nullable to declare it optional, or " +
                "remove the ignore condition.");
    }

    /// <summary>
    /// Replaces the schema node for <see cref="Elarion.Abstractions.ElarionFile"/> — opaque to the exporter because the type
    /// serializes through its custom converter — with the converter's fixed base64 envelope, wherever the type
    /// appears (a method's whole result, or a property inside a params/result DTO for uploads). <c>data</c>
    /// carries <c>format: "byte"</c> like <c>[Base64String]</c> properties, and the object is marked
    /// <c>x-elarion-file: true</c> so the TypeScript client generator maps it to a native <c>File</c> instead
    /// of a plain envelope interface.
    /// </summary>
    private static JsonNode MapFilePayload(JsonSchemaExporterContext ctx, JsonNode schema) {
        // A collection of files: the exporter leaves out the "items" of a converter-backed element (see
        // MapUploadPayload), so the list would export as an array of anything; put the envelope back.
        if (ctx.TypeInfo is { Kind: JsonTypeInfoKind.Enumerable } collection
            && collection.ElementType == typeof(Abstractions.ElarionFile)
            && schema is JsonObject array
            && !array.ContainsKey("items")) {
            array["items"] = FileNode();
            return schema;
        }

        return ctx.TypeInfo.Type == typeof(Abstractions.ElarionFile) ? FileNode() : schema;
    }

    internal static JsonObject FileNode() {
        return new JsonObject {
            ["type"] = "object",
            ["x-elarion-file"] = true,
            ["description"] = "A binary file payload; data is the base64-encoded content.",
            ["properties"] = new JsonObject {
                ["contentType"] = new JsonObject { ["type"] = "string" },
                ["fileName"] = new JsonObject { ["type"] = "string" },
                ["data"] = new JsonObject { ["type"] = "string", ["format"] = "byte" }
            },
            ["required"] = new JsonArray("contentType", "data")
        };
    }

    /// <summary>
    /// Replaces the schema node for <see cref="Elarion.Abstractions.UploadedFile"/>, opaque to the exporter because the
    /// type serializes through its converter, with the converter's wire form: a string, the blob id of a staged upload
    /// (ADR-0105). The node is marked <c>x-elarion-upload: true</c> so the TypeScript client generator accepts a
    /// native <c>File</c> there and uploads it before the call. The replacement drops the exporter's own nullability,
    /// so a nullable member gets <c>null</c> back from the property's annotation.
    /// </summary>
    private static JsonNode MapUploadPayload(JsonSchemaExporterContext ctx, JsonNode schema, SchemaDirection direction) {
        if (ctx.TypeInfo.Type == typeof(Abstractions.UploadedFile))
            return UploadNode(
                ctx.PropertyInfo is { } property
                && (direction == SchemaDirection.Request ? property.IsSetNullable : property.IsGetNullable),
                FindUploadLimits(ctx.PropertyInfo));

        // The exporter leaves out the "items" of a collection whose element schema accepts anything, which is what a
        // converter-backed element exports as, before this transform ever sees the element: put it back. The member's
        // declared limits apply to every file of the collection.
        if (ctx.TypeInfo is { Kind: JsonTypeInfoKind.Enumerable } collection
            && collection.ElementType == typeof(Abstractions.UploadedFile)
            && schema is JsonObject array
            && !array.ContainsKey("items"))
            array["items"] = UploadNode(false, FindUploadLimits(ctx.PropertyInfo));

        return schema;
    }

    /// <summary>The vendor keyword carrying an upload member's declared largest size in bytes (<see cref="UploadLimitsAttribute"/>).</summary>
    internal const string MaxBytesKeyword = "x-elarion-max-bytes";

    /// <summary>The vendor keyword carrying an upload member's declared accepted media types (<see cref="UploadLimitsAttribute"/>).</summary>
    internal const string ContentTypesKeyword = "x-elarion-content-types";

    /// <summary>The vendor keyword carrying an upload member's declared accepted file extensions (<see cref="UploadLimitsAttribute"/>).</summary>
    internal const string FileExtensionsKeyword = "x-elarion-file-extensions";

    private static JsonObject UploadNode(bool nullable, UploadLimitsAttribute? limits) {
        var node = new JsonObject {
            ["type"] = nullable ? new JsonArray("string", "null") : "string",
            ["x-elarion-upload"] = true,
            ["description"] = "A file staged through the upload endpoint; the value is the blob id it answered with."
        };

        // Declared limits (ADR-0100) travel next to the marker, so a client that predates them still sees an upload.
        if (limits?.MaxBytes > 0) node[MaxBytesKeyword] = limits.MaxBytes;
        if (limits?.ContentTypes is { Length: > 0 } contentTypes) node[ContentTypesKeyword] = StringArray(contentTypes);
        if (limits?.FileExtensions is { Length: > 0 } extensions) node[FileExtensionsKeyword] = StringArray(extensions);

        return node;

        static JsonArray StringArray(string[] values) {
            return new JsonArray(values.Select(static v => (JsonNode?)JsonValue.Create(v)).ToArray());
        }
    }

    // [UploadLimits] on the member, or on the positional record's constructor parameter.
    private static UploadLimitsAttribute? FindUploadLimits(JsonPropertyInfo? property) {
        return FindUploadLimits(property?.AttributeProvider) ?? FindUploadLimits(property?.AssociatedParameter?.AttributeProvider);
    }

    private static UploadLimitsAttribute? FindUploadLimits(ICustomAttributeProvider? provider) {
        return provider?.GetCustomAttributes(typeof(UploadLimitsAttribute), true) is [UploadLimitsAttribute found, ..]
            ? found
            : null;
    }

    /// <summary>
    /// The schema of one payload as the export writes it into <c>params</c> (what the application reads) or <c>result</c>
    /// (what it writes), with descriptions, constraints, the size of whole numbers and what a reader fills in.
    /// </summary>
    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    [RequiresDynamicCode(SchemaReflectionMessage)]
    internal static JsonNode BuildPayloadSchema(Type type, JsonSerializerOptions options, SchemaDirection direction) {
        return BuildSchemaNode(type, options, direction,
            direction == SchemaDirection.Request ? InjectReflectedRequestAnnotations : InjectReflectedResponseAnnotations);
    }

    /// <summary>
    /// Composes the reflective per-property transforms applied to the full schema export: the
    /// <see cref="DescriptionAttribute"/> description plus the DataAnnotations constraint keywords, per direction.
    /// </summary>
    private static JsonNode InjectReflectedRequestAnnotations(JsonSchemaExporterContext ctx, JsonNode schema) {
        return InjectReflectedConstraints(ctx, InjectReflectedDescription(ctx,
            InjectReaderFills(ctx, InjectIntegerFormat(ctx, schema))), SchemaDirection.Request);
    }

    /// <inheritdoc cref="InjectReflectedRequestAnnotations"/>
    private static JsonNode InjectReflectedResponseAnnotations(JsonSchemaExporterContext ctx, JsonNode schema) {
        return InjectVisibleWith(ctx,
            InjectReflectedConstraints(ctx, InjectReflectedDescription(ctx, InjectIntegerFormat(ctx, schema)),
                SchemaDirection.Response));
    }

    /// <summary>
    /// The vendor keyword beside <c>required</c> naming the members of a request object that the schema asks for and that
    /// the reader does without: one that is not nullable and that System.Text.Json does not require, such as
    /// <c>public int Count { get; init; }</c>, is read as its type's default when it is missing (ADR-0315).
    /// </summary>
    internal const string ReaderFillsKeyword = "x-elarion-reader-fills";

    // Runs after ApplyRequiredness, on the same node, so the list is a part of `required`.
    private static JsonNode InjectReaderFills(JsonSchemaExporterContext ctx, JsonNode schema) {
        if (ctx.TypeInfo.Kind != JsonTypeInfoKind.Object
            || schema is not JsonObject obj
            || obj["required"] is not JsonArray required)
            return schema;

        var filled = new JsonArray();
        foreach (var property in ctx.TypeInfo.Properties)
            if (!property.IsRequired && required.Any(name => name?.GetValue<string>() == property.Name))
                filled.Add((JsonNode?)JsonValue.Create(property.Name));
        if (filled.Count > 0) obj[ReaderFillsKeyword] = filled;

        return schema;
    }

    /// <summary>
    /// The vendor keyword beside <c>type</c> with the declared values of an enum that is written as a number, of a
    /// <c>[Flags]</c> enum its bits. A reader refuses any other number (ADR-0130), so a value that is taken out is a break of what was sent or stored (ADR-0315). It is no
    /// <c>enum</c>, which would turn the member's type in a generated client from a number into a list of them.
    /// </summary>
    internal const string EnumNumbersKeyword = "x-elarion-enum-numbers";

    // The size of a whole number, which JSON Schema leaves open: a value of the last release that is a long does not read
    // as an int, and a number that is no value of an enum does not read as one.
    private static JsonNode InjectIntegerFormat(JsonSchemaExporterContext ctx, JsonNode schema) {
        if (schema is not JsonObject obj || obj.ContainsKey("format") || !IsIntegerSchema(obj)) return schema;

        var type = Nullable.GetUnderlyingType(ctx.TypeInfo.Type) ?? ctx.TypeInfo.Type;
        var format = Type.GetTypeCode(type) switch {
            TypeCode.Byte => "uint8",
            TypeCode.SByte => "int8",
            TypeCode.Int16 => "int16",
            TypeCode.UInt16 => "uint16",
            TypeCode.Int32 => "int32",
            TypeCode.UInt32 => "uint32",
            TypeCode.Int64 => "int64",
            TypeCode.UInt64 => "uint64",
            _ => null
        };
        if (format is not null) obj["format"] = format;
        if (type.IsEnum)
            obj[EnumNumbersKeyword] = new JsonArray([
                .. EnumNumbers(type).Distinct().Select(static value => JsonNode.Parse(value))
            ]);

        return schema;
    }

    // The numbers a reader accepts. Of [Flags] these are all combinations, so the list has the bits: a name for a combination
    // may go without a number being refused.
    private static IEnumerable<string> EnumNumbers(Type type) {
        var declared = Enum.GetValuesAsUnderlyingType(type).Cast<object>();
        if (!type.IsDefined(typeof(FlagsAttribute), inherit: false))
            return declared.Select(static value => FormattableString.Invariant($"{value}"));

        var all = declared.Aggregate(0UL, static (bits, value) =>
            bits | (value is ulong large ? large : unchecked((ulong)Convert.ToInt64(value, CultureInfo.InvariantCulture))));
        return Enumerable.Range(0, 64).Select(static bit => 1UL << bit).Where(bit => (all & bit) != 0)
            .Select(static bit => bit.ToString(CultureInfo.InvariantCulture));
    }

    private static bool IsIntegerSchema(JsonObject schema) {
        return schema["type"] switch {
            JsonValue single => single.TryGetValue<string>(out var type) && type == "integer",
            JsonArray union => union.Any(static node =>
                node is JsonValue value && value.TryGetValue<string>(out var type) && type == "integer"),
            _ => false
        };
    }

    /// <summary>
    /// The vendor keyword naming the permission a caller must hold to receive a response member
    /// (<see cref="VisibleWithAttribute"/>, ADR-0103) — a string, or an array when any one of several permissions shows
    /// it (<see cref="VisibleWithAttribute.AnyOf"/>); the pipeline omits the member for everyone else.
    /// </summary>
    internal const string VisibleWithKeyword = "x-elarion-visible-with";

    /// <summary>
    /// Adds <see cref="VisibleWithKeyword"/> to a response member marked <see cref="VisibleWithAttribute"/> — on the
    /// property, or on the positional record's constructor parameter — so a generated client can say why the member
    /// may be missing.
    /// </summary>
    private static JsonNode InjectVisibleWith(JsonSchemaExporterContext ctx, JsonNode schema) {
        if (ctx.PropertyInfo is not { } property || schema is not JsonObject obj) return schema;

        var attribute = FindVisibleWith(property.AttributeProvider)
                        ?? FindVisibleWith(property.AssociatedParameter?.AttributeProvider);
        if (attribute?.Permissions is { Count: > 0 } permissions)
            obj[VisibleWithKeyword] = permissions.Count == 1
                ? JsonValue.Create(permissions[0])
                : new JsonArray([.. permissions.Distinct(StringComparer.Ordinal).Select(static p => (JsonNode?)p)]);

        return schema;
    }

    private static VisibleWithAttribute? FindVisibleWith(ICustomAttributeProvider? provider) {
        return provider?.GetCustomAttributes(typeof(VisibleWithAttribute), true) is [VisibleWithAttribute found, ..]
            ? found
            : null;
    }

    /// <summary>
    /// Injects a <c>"description"</c> from a property's <see cref="DescriptionAttribute"/> into its schema node.
    /// Reads the attribute reflectively — appropriate for this build-time exporter (the runtime MCP path uses a
    /// generated, reflection-free table instead).
    /// </summary>
    private static JsonNode InjectReflectedDescription(JsonSchemaExporterContext ctx, JsonNode schema) {
        if (ctx.PropertyInfo?.AttributeProvider is { } provider &&
            provider.GetCustomAttributes(typeof(DescriptionAttribute), false)
                is [DescriptionAttribute { Description.Length: > 0 } description, ..] &&
            schema is JsonObject obj)
            obj["description"] = description.Description;

        return schema;
    }

    /// <summary>
    /// The vendor keyword carrying a constraint's explicit error message, keyed by the constraint keyword it
    /// belongs to (e.g. <c>{"pattern": "Code must be three capital letters."}</c>). Read by the TypeScript client
    /// generator so client-side pre-validation reports the same message as the server.
    /// </summary>
    internal const string ErrorMessagesKeyword = "x-elarion-error-messages";

    /// <summary>
    /// Injects JSON Schema validation keywords from a property's
    /// <c>System.ComponentModel.DataAnnotations</c> attributes, mirroring
    /// <c>Microsoft.AspNetCore.OpenApi</c>'s attribute→keyword mapping (plus
    /// <see cref="EmailAddressAttribute"/> → <c>format: "email"</c>,
    /// <see cref="AllowedValuesAttribute"/> → <c>enum</c> and Elarion's <see cref="MaxDecimalPlacesAttribute"/> →
    /// <c>multipleOf</c>) so the operation schema, the MCP tool input
    /// schemas, and the OpenAPI document agree on the same declared constraints (ADR-0027). Attributes apply in
    /// declaration order with last-wins on duplicate keywords, matching Microsoft. Reads the attributes
    /// reflectively — appropriate for this build-time exporter.
    /// <para>
    /// <c>pattern</c> is exported anchored (<c>^(?:…)$</c>): the server's <see cref="RegularExpressionAttribute"/>
    /// requires the whole value to match, while JSON Schema (and every client validator built on it) searches, so
    /// an unanchored export would admit values the server rejects. A <see cref="RequiredAttribute"/> on a string
    /// (with <see cref="RequiredAttribute.AllowEmptyStrings"/> off) rejects empty and whitespace-only values on the
    /// server; it is exported as a not-blank lookahead on the same anchored pattern, combined with a regular
    /// expression when the member has both (the regular expression's explicit message wins the shared keyword).
    /// Requiredness itself still comes from nullability (ADR-0082).
    /// </para>
    /// <para>
    /// Both tightenings apply to <see cref="SchemaDirection.Request"/> schemas only — the server validates requests, and
    /// the schema must reject exactly what it rejects. Results and event payloads are never validated on the server, yet
    /// the generated client parses them: a stored value that predates a constraint (a blank name, a code from before
    /// the pattern) must not fail a read. They keep the pattern as declared and carry no not-blank lookahead.
    /// </para>
    /// </summary>
    /// <remarks>
    /// An attribute with an explicit message (<see cref="ValidationAttribute.ErrorMessage"/> or
    /// <see cref="ValidationAttribute.ErrorMessageResourceName"/>) also records that message under
    /// <see cref="ErrorMessagesKeyword"/> for every keyword it produced, formatted exactly as the server's
    /// validator formats it (<see cref="ValidationAttribute.FormatErrorMessage"/> with the member's display
    /// name), so a client shows the same text before and after the round trip. Resource-based messages are
    /// resolved once, in the exporting process's UI culture. Default framework messages stay out of the schema:
    /// they are generic English text a client library already has its own wording for.
    /// </remarks>
    internal static JsonNode InjectReflectedConstraints(JsonSchemaExporterContext ctx, JsonNode schema) {
        return InjectReflectedConstraints(ctx, schema, SchemaDirection.Request);
    }

    /// <inheritdoc cref="InjectReflectedConstraints(JsonSchemaExporterContext, JsonNode)"/>
    internal static JsonNode InjectReflectedConstraints(
        JsonSchemaExporterContext ctx, JsonNode schema, SchemaDirection direction) {
        if (ctx.PropertyInfo?.AttributeProvider is not { } provider || schema is not JsonObject obj) return schema;

        JsonObject? messages = null;
        // The pattern keyword is assembled after the loop: a regular expression and a not-blank [Required] share it,
        // whichever order they are declared in.
        string? regularExpression = null;
        string? regularExpressionMessage = null;
        var notBlank = false;
        string? notBlankMessage = null;
        // Type patterns intentionally match subclasses: a reusable custom constraint deriving a mapped
        // attribute (e.g. a [Slug] : RegularExpressionAttribute) reaches every schema surface for free.
        foreach (var attribute in provider.GetCustomAttributes(false)) {
            switch (attribute) {
                case RegularExpressionAttribute pattern:
                    regularExpression = pattern.Pattern;
                    regularExpressionMessage = ExplicitErrorMessage(pattern, provider);
                    continue;
                case RequiredAttribute { AllowEmptyStrings: false } required
                    when direction == SchemaDirection.Request && IsStringSchema(obj):
                    notBlank = true;
                    notBlankMessage = ExplicitErrorMessage(required, provider);
                    continue;
            }

            var keywords = ApplyConstraint(obj, attribute);
            if (keywords.Length == 0) continue;

            // Last-wins per keyword, like the keyword itself: a later attribute without an explicit message
            // must not leave an earlier attribute's message attached to its own bound.
            var message = ExplicitErrorMessage((ValidationAttribute)attribute, provider);
            foreach (var keyword in keywords)
                if (message is null) messages?.Remove(keyword);
                else (messages ??= new JsonObject())[keyword] = message;
        }

        if (regularExpression is not null || notBlank) {
            obj["pattern"] = direction == SchemaDirection.Request
                ? AnchoredPattern(regularExpression, notBlank)
                : regularExpression;
            if ((regularExpressionMessage ?? notBlankMessage) is { } patternMessage)
                (messages ??= new JsonObject())["pattern"] = patternMessage;
        }

        if (messages is { Count: > 0 }) obj[ErrorMessagesKeyword] = messages;

        return schema;
    }

    /// <summary>
    /// The exported <c>pattern</c>: <paramref name="regularExpression"/> (or any text) anchored to the whole value,
    /// preceded by a not-blank lookahead when <paramref name="notBlank"/>. Both lookahead and non-capturing groups
    /// mean the same in .NET and ECMAScript regular expressions. A pattern that already anchors both ends (and has
    /// no top-level alternation the anchors would not cover) is exported unchanged.
    /// </summary>
    internal static string AnchoredPattern(string? regularExpression, bool notBlank) {
        if (notBlank) return $@"^(?=[\s\S]*\S)(?:{regularExpression ?? @"[\s\S]*"})$";

        return IsWhollyAnchored(regularExpression!) ? regularExpression! : $"^(?:{regularExpression})$";
    }

    // "^…$" with no '|' outside a group or character class: the anchors then bind every alternative, so the pattern
    // already means a full match. Escapes are skipped so "\$" or "\|" do not count; anything unusual wraps.
    private static bool IsWhollyAnchored(string pattern) {
        if (pattern.Length < 2 || pattern[0] != '^' || pattern[^1] != '$') return false;

        var depth = 0;
        var inClass = false;
        for (var i = 1; i < pattern.Length - 1; i++)
            switch (pattern[i]) {
                case '\\':
                    // The closing '$' must not be the escaped character.
                    if (i + 1 == pattern.Length - 1) return false;

                    i++;
                    break;
                case '[' when !inClass:
                    inClass = true;
                    break;
                case ']' when inClass:
                    inClass = false;
                    break;
                case '(' when !inClass:
                    depth++;
                    break;
                case ')' when !inClass:
                    depth--;
                    break;
                case '|' when !inClass && depth == 0:
                    return false;
            }

        return depth == 0 && !inClass;
    }

    private static bool IsStringSchema(JsonObject schema) {
        return schema["type"] switch {
            JsonValue single => single.TryGetValue<string>(out var type) && type == "string",
            JsonArray union => union.Any(static node =>
                node is JsonValue value && value.TryGetValue<string>(out var type) && type == "string"),
            _ => false
        };
    }

    /// <summary>
    /// Writes the JSON Schema keywords one DataAnnotations attribute maps to and returns the keywords written
    /// (empty for an attribute without a mapping, or a <see cref="RangeAttribute"/> bound that does not fit).
    /// </summary>
    private static string[] ApplyConstraint(JsonObject obj, object attribute) {
        switch (attribute) {
            case RangeAttribute range:
                return ApplyRange(obj, range);
            case MinLengthAttribute minLength: {
                var keyword = IsArraySchema(obj) ? "minItems" : "minLength";
                obj[keyword] = minLength.Length;
                return [keyword];
            }
            case MaxLengthAttribute maxLength: {
                var keyword = IsArraySchema(obj) ? "maxItems" : "maxLength";
                obj[keyword] = maxLength.Length;
                return [keyword];
            }
            case LengthAttribute length: {
                var isArray = IsArraySchema(obj);
                obj[isArray ? "minItems" : "minLength"] = length.MinimumLength;
                obj[isArray ? "maxItems" : "maxLength"] = length.MaximumLength;
                return isArray ? ["minItems", "maxItems"] : ["minLength", "maxLength"];
            }
            case StringLengthAttribute stringLength:
                if (stringLength.MinimumLength > 0) obj["minLength"] = stringLength.MinimumLength;

                obj["maxLength"] = stringLength.MaximumLength;
                return stringLength.MinimumLength > 0 ? ["minLength", "maxLength"] : ["maxLength"];
            case UrlAttribute:
                obj["format"] = "uri";
                return ["format"];
            case EmailAddressAttribute:
                obj["format"] = "email";
                return ["format"];
            case Base64StringAttribute:
                obj["format"] = "byte";
                return ["format"];
            case MaxDecimalPlacesAttribute places:
                // The exact decimal step (0.1, not the double 0.1000000000000000055…), written as a JSON number.
                obj["multipleOf"] = places.Step;
                return ["multipleOf"];
            case AllowedValuesAttribute allowedValues: {
                // A nullable member lets null pass (the generated validation metadata adds it, like [Range] ignores
                // a missing value), and JSON Schema's enum applies to null too, so the export lists it as well.
                var values = allowedValues.Values;
                if (IsNullableSchema(obj) && !values.Contains(null)) values = [.. values, null];

                obj["enum"] = CreateEnumArray(values);
                return ["enum"];
            }
            default:
                return [];
        }
    }

    /// <summary>
    /// The message the server reports for a violation of <paramref name="attribute"/> when the attribute declares
    /// one explicitly, or <see langword="null"/> when it relies on the framework default. Formats with the same
    /// display name the generated validation metadata uses: <c>[Display(Name = …)]</c>, else the CLR member name.
    /// </summary>
    private static string? ExplicitErrorMessage(ValidationAttribute attribute, ICustomAttributeProvider provider) {
        if (attribute.ErrorMessageResourceName is null &&
            (attribute.ErrorMessage is not { } message || message == FrameworkDefaultMessage(attribute)))
            return null;

        var displayName = provider.GetCustomAttributes(typeof(DisplayAttribute), false)
            is [DisplayAttribute { Name.Length: > 0 } display, ..]
            ? display.Name
            : (provider as MemberInfo)?.Name ?? string.Empty;

        try {
            return attribute.FormatErrorMessage(displayName);
        }
        catch (InvalidOperationException ex) {
            throw new InvalidOperationException(
                $"Cannot export the error message of [{attribute.GetType().Name}] on '{displayName}': {ex.Message}",
                ex);
        }
    }

    /// <summary>
    /// The built-in message a <see cref="DataTypeAttribute"/>-derived framework attribute reports through
    /// <see cref="ValidationAttribute.ErrorMessage"/> without being given one (the other mapped attributes keep
    /// their default behind a resource accessor, so their <c>ErrorMessage</c> is <see langword="null"/>). Built
    /// per call so it follows the current UI culture like the attribute instance did.
    /// </summary>
    private static string? FrameworkDefaultMessage(ValidationAttribute attribute) {
        return attribute switch {
            EmailAddressAttribute => new EmailAddressAttribute().ErrorMessage,
            UrlAttribute => new UrlAttribute().ErrorMessage,
            Base64StringAttribute => new Base64StringAttribute().ErrorMessage,
            _ => null
        };
    }

    /// <summary>
    /// Converts <see cref="AllowedValuesAttribute"/> values — compile-time constants: strings, numbers,
    /// booleans, or <c>null</c> — to a JSON Schema <c>enum</c> array, preserving declaration order. The
    /// generated TypeScript client maps the keyword to <c>z.enum</c>/literal unions, so a declared value set
    /// (e.g. a configuration-variant vocabulary) pre-validates client-side like every other constraint.
    /// </summary>
    private static JsonArray CreateEnumArray(IReadOnlyList<object?> values) {
        var array = new JsonArray();
        foreach (var value in values) {
            // The statically-typed local keeps overload resolution on the primitive-safe Add(JsonNode?) —
            // the generic Add<T> is RequiresDynamicCode and would break the IsAotCompatible contract.
            JsonNode? node = value switch {
                null => null,
                string text => JsonValue.Create(text),
                bool flag => JsonValue.Create(flag),
                int number => JsonValue.Create(number),
                long number => JsonValue.Create(number),
                short number => JsonValue.Create(number),
                byte number => JsonValue.Create(number),
                double number => JsonValue.Create(number),
                float number => JsonValue.Create(number),
                decimal number => JsonValue.Create(number),
                char character => JsonValue.Create(character.ToString()),
                _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture))
            };
            array.Add(node);
        }

        return array;
    }

    private static string[] ApplyRange(JsonObject schema, RangeAttribute range) {
        string? minimumKeyword = null;
        string? maximumKeyword = null;
        if (TryConvertRangeOperand(range.Minimum, out var minimum)) {
            minimumKeyword = range.MinimumIsExclusive ? "exclusiveMinimum" : "minimum";
            schema[minimumKeyword] = minimum;
        }

        if (TryConvertRangeOperand(range.Maximum, out var maximum)) {
            maximumKeyword = range.MaximumIsExclusive ? "exclusiveMaximum" : "maximum";
            schema[maximumKeyword] = maximum;
        }

        return (minimumKeyword, maximumKeyword) switch {
            ({ } min, { } max) => [min, max],
            ({ } min, null) => [min],
            (null, { } max) => [max],
            _ => []
        };
    }

    /// <summary>
    /// Normalizes a <see cref="RangeAttribute"/> operand — <c>int</c>/<c>double</c> from the numeric constructors
    /// or a string from the <c>Range(typeof(decimal), "…", "…")</c> form — to a decimal emitted as a JSON number.
    /// Parses with the invariant culture and skips a bound that does not fit a decimal (e.g.
    /// <see cref="double.MaxValue"/>), the same tolerance Microsoft's OpenAPI mapping applies.
    /// </summary>
    private static bool TryConvertRangeOperand(object? operand, out decimal value) {
        switch (operand) {
            case int intValue:
                value = intValue;
                return true;
            case decimal decimalValue:
                // A Range(typeof(decimal), …) bound once the attribute has formatted a message (it converts then).
                value = decimalValue;
                return true;
            case double doubleValue:
                return decimal.TryParse(
                    doubleValue.ToString(CultureInfo.InvariantCulture),
                    NumberStyles.Any,
                    CultureInfo.InvariantCulture,
                    out value);
            case string stringValue:
                return decimal.TryParse(stringValue, NumberStyles.Any, CultureInfo.InvariantCulture, out value);
            default:
                value = default;
                return false;
        }
    }

    // Whether a schema node's type is a union that admits null (["integer","null"]), the shape of a nullable member.
    private static bool IsNullableSchema(JsonObject schema) {
        return schema["type"] is JsonArray union && union.Any(static node =>
            node is JsonValue value && value.TryGetValue<string>(out var type) && type == "null");
    }

    /// <summary>
    /// Whether a schema node's <c>type</c> is (or, for a nullable union like <c>["array","null"]</c>, contains)
    /// <c>"array"</c> — the switch between <c>minLength</c>/<c>maxLength</c> and <c>minItems</c>/<c>maxItems</c>.
    /// </summary>
    private static bool IsArraySchema(JsonObject schema) {
        return schema["type"] switch {
            JsonValue single => single.TryGetValue<string>(out var type) && type == "array",
            JsonArray union => union.Any(static node =>
                node is JsonValue value && value.TryGetValue<string>(out var type) && type == "array"),
            _ => false
        };
    }

    internal static JsonNode NormalizeNumericType(JsonSchemaExporterContext ctx, JsonNode schema) {
        if (schema is not JsonObject obj ||
            obj["type"] is not JsonArray typeArr ||
            !obj.ContainsKey("pattern"))
            return schema;

        var types = typeArr
            .Select(t => t?.GetValue<string>())
            .Where(t => t is not null)
            .ToList()!;

        var numericType = types.FirstOrDefault(t => t is "number" or "integer");
        if (numericType is null || !types.Contains("string")) return schema;

        obj.Remove("pattern");
        var remaining = types.Where(t => t != "string").ToList();
        obj["type"] = remaining.Count == 1
            ? (JsonNode)remaining[0]!
            : new JsonArray(remaining.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray());

        return schema;
    }

    [RequiresUnreferencedCode(SchemaReflectionMessage)]
    [RequiresDynamicCode(SchemaReflectionMessage)]
    internal static JsonSerializerOptions CreateSchemaOptions(JsonSerializerOptions? jsonOptions) {
        var options = jsonOptions is null
            ? new JsonSerializerOptions {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                Converters = { new JsonStringEnumConverter() }
            }
            : new JsonSerializerOptions(jsonOptions);

        if (options.TypeInfoResolver is null && options.TypeInfoResolverChain.Count == 0)
            options.TypeInfoResolver = new DefaultJsonTypeInfoResolver();

        return options;
    }
}
