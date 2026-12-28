using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Elarion.Generators;

/// <summary>
/// Shared discovery for <c>[Elarion.Abstractions.Operation]</c> handlers (including MCP metadata) and statement-style
/// <c>Map</c> emission onto the transport-neutral <c>OperationDispatcher</c>, consumed by
/// <see cref="AppModuleDiscoveryGenerator"/> for the module-grouped, feature-flag-gated registration (the only
/// transport-wiring path).
/// </summary>
internal static class RpcMethodEmission {
    public const string OperationAttributeMetadataName = "Elarion.Abstractions.OperationAttribute";
    public const string McpToolAttributeMetadataName = "Elarion.Abstractions.McpToolAttribute";
    private const string DescriptionAttributeMetadataName = "System.ComponentModel.DescriptionAttribute";

    // Suffixes stripped from a handler type name when inferring an operation name (e.g. CreateClientCommand -> createClient).
    private static readonly string[] OperationNameSuffixes = ["Handler", "Command", "Query", "Request"];

    public static readonly DiagnosticDescriptor UnmatchedModule = new(
        "ELRPC001",
        "Handler is not in any module",
        "Handler '{0}' is annotated with [Operation] but its namespace is not under any [AppModule]; it will be "
        + "registered unconditionally (not gated by a module feature flag)",
        "Elarion.Operations",
        DiagnosticSeverity.Warning,
        true);

    // An operation can refuse (ADR-0245, point 8): its check of who may call answers a Result, so an [Operation] whose
    // response is not one would be a way in that cannot be guarded.
    public static readonly DiagnosticDescriptor MissingHandlerShape = new(
        "ELRPC002",
        "An operation does not answer a Result",
        "Handler '{0}' is annotated with [Operation] but does not implement IHandler<TRequest, TResponse> with a "
        + "Result<T> response, so it could not refuse a caller; answer a Result, or remove [Operation] and send it in "
        + "process only",
        "Elarion.Operations",
        DiagnosticSeverity.Error,
        true);

    public static readonly DiagnosticDescriptor DuplicateOperationName = new(
        "ELRPC003",
        "Duplicate operation name",
        "Operation name '{0}' is produced by more than one handler; operation names must be unique across the bus — "
        + "give one an explicit [Operation(\"...\")] name (inferred names can collide)",
        "Elarion.Operations",
        DiagnosticSeverity.Warning,
        true);

    public static readonly DiagnosticDescriptor McpCustomizationIgnored = new(
        "ELMCP003",
        "MCP customization is ignored",
        "Handler '{0}' uses [McpTool] but MCP does not carry operation '{1}': {2}",
        "Elarion.Mcp",
        DiagnosticSeverity.Warning,
        true);

    public static readonly DiagnosticDescriptor UnreadResource = new(
        "ELRPC014",
        "A written resource is read by no query",
        "Operation '{0}' declares [Writes(\"{1}\")], but no query of the application reads '{1}', so the declaration "
        + "invalidates nothing — check the spelling, or declare [Reads(\"{1}\")] on the queries that show it",
        "Elarion.Operations",
        DiagnosticSeverity.Warning,
        true);

    public static readonly DiagnosticDescriptor ResourceDeclarationOnWrongKind = new(
        "ELRPC015",
        "[Reads] or [Writes] does not match the request kind",
        "Handler '{0}' declares [{1}] but its request is {2}; a query declares what it reads ([Reads]) and any other "
        + "operation what it writes ([Writes]), so this declaration is ignored",
        "Elarion.Operations",
        DiagnosticSeverity.Warning,
        true);

    // Spec 0086, FR-008: a transport carries what it can. Only a Transports argument that names a transport that routes
    // by name is an error; without one, such an operation is on none of them.
    public static readonly DiagnosticDescriptor NotCarriedByName = new(
        "ELRPC005",
        "A transport that routes by name cannot carry this operation",
        "Operation '{0}' {1}, which the operation wire, MCP, connections and agents cannot carry, but its Transports name "
        + "one of them; remove the Transports argument or set it to OperationTransports.None{2}",
        "Elarion.Operations",
        DiagnosticSeverity.Error,
        true);

    // Spec 0161, FR-023. The build of the application checks all composed modules; a dispatcher checks again at start.
    public static readonly DiagnosticDescriptor FormerNameTaken = new(
        "ELRPC035",
        "A former name of an operation is taken",
        "Operation '{0}' keeps the former name '{1}' in its Aliases, which is {2}; a call under it would mean either. "
        + "Remove it from the Aliases{3}.",
        "Elarion.Operations",
        DiagnosticSeverity.Error,
        true);

    public sealed record ParameterDescription(string PropertyName, string Description);

    /// <summary>One <c>[ClientTag(key, value)]</c> hint.</summary>
    public sealed record ClientTag(string Key, string Value);

    /// <summary>
    /// What a client may know before calling the operation (<c>OperationClientMetadata</c> at run time): the
    /// requirements it can evaluate, a flag for the ones only the server can, and its tags. Collections are
    /// ordinal-sorted so the emitted registration and the manifest entry are deterministic.
    /// </summary>
    public sealed record ClientMetadata(
        bool AllowAnonymous,
        bool RequiresAuthentication,
        EquatableArray<string> Permissions,
        EquatableArray<string> Roles,
        bool HasServerChecks,
        EquatableArray<ClientTag> Tags,
        // Each [RequirePermission] with alternatives (AnyOf), in declaration order: its own permission first, as C#
        // expressions like ClientMemberPermission.AnyOf.
        EquatableArray<EquatableArray<string>> AnyOfPermissions = default,
        // [RequirePermissionFor], in declaration order (ADR-0121).
        EquatableArray<ClientMemberPermission> MemberPermissions = default,
        // The operation requires the permission named like it (ADR-0141), which ClientRequirementScopes adds to
        // Permissions once it knows the resolved name; a model leaving that stage, or decoded from a manifest, has it
        // resolved and this flag cleared.
        bool TakesOperationPermission = false) {
        public bool IsEmpty =>
            !AllowAnonymous && !RequiresAuthentication && Permissions.IsEmpty && Roles.IsEmpty && !HasServerChecks
            && Tags.IsEmpty && AnyOfPermissions.IsEmpty && MemberPermissions.IsEmpty && !TakesOperationPermission;
    }

    /// <summary>
    /// One <c>[RequirePermissionFor]</c> as a client may know it (<c>ClientMemberPermission</c> at run time): the CLR
    /// member path, the permission of each enum member by its CLR name, and the <c>AnyOf</c> permissions as C#
    /// expressions — a literal, or a reference to the generated catalog (<see cref="MemberPermissionDiscovery.CatalogPlaceholder"/>
    /// until <see cref="ClientRequirementScopes"/> resolves it for the current compilation).
    /// </summary>
    public sealed record ClientMemberPermission(
        string Member,
        EquatableArray<MemberPermissionDiscovery.PermissionValue> Values,
        EquatableArray<string> AnyOf);

    /// <summary>
    /// What an operation reads (a query) or writes (anything else) for client invalidation (ADR-0124): whether the
    /// resource of its operation name counts, and the resources <c>[Reads]</c>/<c>[Writes]</c> add, ordinal-sorted.
    /// <see cref="IsExplicit"/> is set when the handler declared an attribute, so the schema exports the list.
    /// </summary>
    public sealed record ResourceDeclaration(
        bool IsQuery,
        bool IncludeNameResource,
        EquatableArray<string> Declared,
        bool IsExplicit) {
        public static ResourceDeclaration Default(bool isQuery) {
            return new ResourceDeclaration(isQuery, true, default, false);
        }

        /// <summary>The resources of the operation named <paramref name="methodName"/>, ordinal-sorted.</summary>
        public IReadOnlyList<string> Resolve(string methodName) {
            var resources = new SortedSet<string>(StringComparer.Ordinal);
            if (IncludeNameResource && NameResource(methodName) is { } nameResource)
                resources.Add(nameResource);
            foreach (var resource in Declared)
                resources.Add(resource);
            return resources.ToList();
        }

        /// <summary>The prefix of an operation name up to its last dot; <see langword="null"/> without a dot.</summary>
        public static string? NameResource(string methodName) {
            var dot = methodName.LastIndexOf('.');
            return dot > 0 ? methodName.Substring(0, dot) : null;
        }
    }

    public sealed record Model(
        string MethodName,
        string HandlerNamespace,
        string RequestTypeFqn,
        string ResponseTypeFqn,
        string? ToolName,
        bool OnRpc,
        bool OnMcp,
        bool OnConnection,
        string? Description,
        EquatableArray<ParameterDescription> Parameters,
        bool IsNameInferred,
        bool IsIdempotent,
        EquatableArray<ErrorContractDiscovery.ErrorDeclaration> Errors,
        // The handler's CLR metadata name, so ErrorContractScopes can re-resolve it from the current compilation.
        // Only a current-compilation model carries it: a model decoded from a referenced manifest already holds its
        // complete contract.
        string? HandlerMetadataName = null,
        // Null only for a model decoded from a manifest written before client metadata existed.
        ClientMetadata? Client = null,
        // Null only for a model decoded from a manifest written before resources existed (ADR-0124).
        ResourceDeclaration? Resources = null,
        // Whether an agent may call the operation (OperationTransports.Agent, ADR-0207). A model decoded from a manifest
        // written before the flag existed carries false: that compilation never opted into the agent surface.
        bool OnAgent = false,
        // [RequestLimits] on the handler (ADR-0220), which the operation wire enforces; null without one.
        long? MaxRequestBytes = null,
        // [RateLimit] on the handler (ADR-0286), the policy every transport asks; null without one.
        string? RateLimit = null,
        // The operation's former names (Aliases, ADR-0315), whole and verbatim, without a repeated one.
        EquatableArray<string> Aliases = default
    );

    /// <summary>
    /// Emits one statement-style <c>Map</c> registration onto the neutral <paramref name="registryVar"/>
    /// (<c>OperationDispatcher</c>) using the entry's (already module-resolved) operation name and transport flags.
    /// A handler carrying <c>[Idempotent]</c> is registered with <c>idempotent: true</c> so the exported schema
    /// advertises it and the generated TypeScript client attaches an idempotency key by default. The operation's
    /// declared error contract (ADR-0080) is registered with it, so the schema export lists the errors and the
    /// runtime verifies handler failures against them.
    /// </summary>
    /// <remarks>
    /// <paramref name="module"/> is the module the operation belongs to (ADR-0162), written into its client metadata so
    /// the schema names it per method and an export can be filtered to one module; <see langword="null"/> for an
    /// operation under no module. It never changes the operation name.
    /// </remarks>
    public static void AppendMapHandler(
        StringBuilder sb, Model entry, string indent, string registryVar, string? module = null) {
        var client = entry.Client is { IsEmpty: false } || module is not null
            ? $", client: {ClientExpression(entry.Client, module)}"
            : "";
        sb.AppendLine(
            $"{indent}{registryVar}.Map<{entry.RequestTypeFqn}, {entry.ResponseTypeFqn}>("
            + $"{Literal(entry.MethodName)}, {TransportsExpression(entry)}"
            + (entry.IsIdempotent ? ", idempotent: true" : "")
            + $", errors: {ErrorsExpression(entry)}"
            + client
            + (entry.MaxRequestBytes is { } maxRequestBytes
                ? FormattableString.Invariant($", maxRequestBytes: {maxRequestBytes}L")
                : "")
            + (entry.RateLimit is { } rateLimit ? $", rateLimit: {Literal(rateLimit)}" : "")
            + (entry.Aliases.IsEmpty ? "" : $", aliases: {AliasesExpression(entry)}")
            + ");");
    }

    /// <summary>The former names of <paramref name="entry"/> as a C# expression.</summary>
    internal static string AliasesExpression(Model entry) {
        return $"new string[] {{ {string.Join(", ", entry.Aliases.Select(Literal))} }}";
    }

    internal static string ClientExpression(ClientMetadata? client, string? module) {
        var members = new List<string>();
        if (module is not null) members.Add($"Module = {Literal(module)}");
        if (client is null)
            return $"new global::Elarion.Abstractions.Dispatch.OperationClientMetadata {{ {string.Join(", ", members)} }}";

        if (client.AllowAnonymous) members.Add("AllowAnonymous = true");
        if (client.RequiresAuthentication) members.Add("RequiresAuthentication = true");
        if (!client.Permissions.IsEmpty)
            members.Add($"Permissions = new string[] {{ {string.Join(", ", client.Permissions.Select(Literal))} }}");
        if (!client.AnyOfPermissions.IsEmpty)
            members.Add("AnyOfPermissions = new string[][] { "
                        + string.Join(", ", client.AnyOfPermissions.Select(static p => $"new string[] {{ {string.Join(", ", p)} }}"))
                        + " }");
        if (!client.Roles.IsEmpty)
            members.Add($"Roles = new string[] {{ {string.Join(", ", client.Roles.Select(Literal))} }}");
        if (!client.MemberPermissions.IsEmpty)
            members.Add("MemberPermissions = new global::Elarion.Abstractions.Dispatch.ClientMemberPermission[] { "
                        + string.Join(", ", client.MemberPermissions.Select(MemberPermissionExpression)) + " }");
        if (client.HasServerChecks) members.Add("HasServerChecks = true");
        if (!client.Tags.IsEmpty)
            members.Add("Tags = new global::System.Collections.Generic.Dictionary<string, string> { "
                        + string.Join(", ", client.Tags.Select(static t => $"[{Literal(t.Key)}] = {Literal(t.Value)}"))
                        + " }");

        return $"new global::Elarion.Abstractions.Dispatch.OperationClientMetadata {{ {string.Join(", ", members)} }}";
    }

    private static string MemberPermissionExpression(ClientMemberPermission permission) {
        var values = string.Join(", ",
            permission.Values.Select(static v => $"[{Literal(v.EnumMember)}] = {Literal(v.Permission)}"));
        return "new global::Elarion.Abstractions.Dispatch.ClientMemberPermission { "
               + $"Member = {Literal(permission.Member)}, "
               + $"Permissions = new global::System.Collections.Generic.Dictionary<string, string> {{ {values} }}"
               + (permission.AnyOf.IsEmpty ? "" : $", AnyOf = new string[] {{ {string.Join(", ", permission.AnyOf)} }}")
               + " }";
    }

    private const string AllowAnonymousAttributeName = "Elarion.Abstractions.Authorization.AllowAnonymousAttribute";
    private const string RequirePermissionAttributeName = "Elarion.Abstractions.Authorization.RequirePermissionAttribute";
    private const string RequireRoleAttributeName = "Elarion.Abstractions.Authorization.RequireRoleAttribute";
    private const string ClientTagAttributeName = "Elarion.Abstractions.ClientTagAttribute";

    // Requirements only the server can evaluate: a client sees them as "may be refused".
    private static readonly HashSet<string> ServerCheckAttributeNames = new(StringComparer.Ordinal) {
        "Elarion.Abstractions.Authorization.RequireClaimAttribute",
        "Elarion.Abstractions.Authorization.RequirePolicyAttribute",
        "Elarion.Abstractions.Authorization.RequireResourceAttribute"
    };

    /// <summary>
    /// Reads the client metadata of a handler (its own and its base types' attributes, which are all
    /// <c>Inherited = true</c>, matching the runtime authorization decorator), with the operation's implicit
    /// requirement when it takes one (ADR-0141): an authenticated caller holding the permission named like the
    /// operation. That permission is added in a second stage (<see cref="ClientRequirementScopes"/>), which knows the
    /// resolved name of an inferred operation and also resolves the catalog references of the alternatives (<c>AnyOf</c>).
    /// </summary>
    public static ClientMetadata ReadClientMetadata(INamedTypeSymbol type, ITypeSymbol requestType, Compilation compilation) {
        var allowAnonymous = false;
        var hasServerChecks = false;
        var permissions = new SortedSet<string>(StringComparer.Ordinal);
        var anyOfPermissions = new List<EquatableArray<string>>();
        var roles = new SortedSet<string>(StringComparer.Ordinal);
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var current = type; current is not null; current = current.BaseType) {
            // A derived handler's tag overrides its base's; on one class the last declaration of a key wins.
            var classTags = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var attribute in current.GetAttributes()) {
                var name = attribute.AttributeClass?.ToDisplayString();
                var args = attribute.ConstructorArguments;
                switch (name) {
                    case AllowAnonymousAttributeName:
                        allowAnonymous = true;
                        break;
                    // One that cannot be read is a build error (ELAUTH010) of the handler registration generator.
                    case RequirePermissionAttributeName
                        when MemberPermissionDiscovery.ReadArguments(attribute, compilation) is var (resource, verb, anyOf):
                        var permission = resource + PermissionDiscovery.Separator + verb;
                        var alternatives = anyOf.Prepend(Literal(permission)).Distinct(StringComparer.Ordinal).ToEquatableArray();
                        if (alternatives.Count == 1)
                            permissions.Add(permission);
                        else
                            anyOfPermissions.Add(alternatives);
                        break;
                    case RequireRoleAttributeName when args.Length == 1 && args[0].Value is string role:
                        roles.Add(role);
                        break;
                    case ClientTagAttributeName
                        when args.Length == 2 && args[0].Value is string key && args[1].Value is string value:
                        classTags[key] = value;
                        break;
                    case not null when ServerCheckAttributeNames.Contains(name):
                        hasServerChecks = true;
                        break;
                }
            }

            foreach (var tag in classTags)
                if (!tags.ContainsKey(tag.Key))
                    tags[tag.Key] = tag.Value;
        }

        var sortedTags = tags.OrderBy(static t => t.Key, StringComparer.Ordinal)
            .Select(static t => new ClientTag(t.Key, t.Value))
            .ToEquatableArray();
        // [AllowAnonymous] opts the operation out of authorization entirely, so no requirement applies to it.
        if (allowAnonymous)
            return new ClientMetadata(true, false, EquatableArray<string>.Empty, EquatableArray<string>.Empty, false,
                sortedTags);

        // Read by the code the handler registration generator binds them with, which reports what does not resolve; a
        // declaration left out here is a build error there.
        var memberPermissions = MemberPermissionDiscovery.Read(type, requestType, compilation, null)
            .Select(static requirement => new ClientMemberPermission(requirement.Member, requirement.Values, requirement.AnyOf))
            .ToEquatableArray();
        // An [Operation] responds with Result<T>, so it can always refuse a call.
        var takesOperationPermission = OperationDefaults.TakesImplicitRequirement(type, canRefuse: true);
        return new ClientMetadata(
            false,
            takesOperationPermission || permissions.Count > 0 || anyOfPermissions.Count > 0 || roles.Count > 0 || hasServerChecks
            || !memberPermissions.IsEmpty || OperationDefaults.DeclaresCallerRequirement(type),
            permissions.ToEquatableArray(),
            roles.ToEquatableArray(),
            hasServerChecks,
            sortedTags,
            anyOfPermissions.ToEquatableArray(),
            memberPermissions,
            takesOperationPermission);
    }

    internal static string ErrorsExpression(Model entry) {
        const string contract = "global::Elarion.Abstractions.ErrorContract";
        if (entry.Errors.IsEmpty)
            return $"global::System.Array.Empty<{contract}>()";

        var items = entry.Errors.Select(static e =>
            $"new {contract} {{ Code = {Literal(e.Code)}, Kind = global::Elarion.Abstractions.ErrorKind.{e.Kind}"
            + (e.DataTypeFqn is null ? "" : $", DataType = typeof({e.DataTypeFqn})")
            + DecisionExpression(e.Decision)
            + " }");
        return $"new {contract}[] {{ {string.Join(", ", items)} }}";
    }

    // A [RequiresDecision] declaration's answer shape ("1|a,b": per item, options a and b), or nothing.
    private static string DecisionExpression(string? decision) {
        var separator = decision?.IndexOf('|') ?? -1;
        if (decision is null || separator < 0)
            return string.Empty;

        var options = decision.Substring(separator + 1).Split(',').Select(static option => Literal(option));
        return ", Decision = new global::Elarion.Abstractions.DecisionContract { Options = new string[] { "
               + string.Join(", ", options) + " }"
               + (decision.StartsWith("1", StringComparison.Ordinal) ? ", PerItem = true" : string.Empty) + " }";
    }

    /// <summary>The fully-qualified <c>OperationTransports</c> flag expression for an entry's surfaces.</summary>
    public static string TransportsExpression(Model entry) {
        const string ns = "global::Elarion.Abstractions.OperationTransports";
        if (entry.OnRpc && entry.OnMcp && entry.OnConnection && entry.OnAgent)
            return $"{ns}.All";

        var parts = new List<string>(4);
        if (entry.OnRpc)
            parts.Add($"{ns}.Rpc");
        if (entry.OnMcp)
            parts.Add($"{ns}.Mcp");
        if (entry.OnConnection)
            parts.Add($"{ns}.Connection");
        if (entry.OnAgent)
            parts.Add($"{ns}.Agent");
        // OperationTransports.None: an operation that no transport routing by name carries, reached by its type.
        return parts.Count > 0 ? string.Join(" | ", parts) : $"{ns}.None";
    }

    /// <summary>
    /// Reads one discovered <c>[Operation]</c> operation from its attribute-provider context. Shared by
    /// <see cref="ElarionManifestGenerator"/> (which publishes the model and reports the shape diagnostics) and
    /// <see cref="AppModuleDiscoveryGenerator"/> (which registers current-compilation handlers and passes
    /// <paramref name="report"/> <c>null</c> — the manifest generator always runs alongside and owns the
    /// diagnostics), so the two discoveries cannot drift.
    /// </summary>
    public static Model? CreateModel(
        GeneratorAttributeSyntaxContext ctx,
        Action<DiagnosticInfo>? report,
        CancellationToken ct) {
        if (ctx.TargetSymbol is not INamedTypeSymbol type)
            return null;

        var compilation = ctx.SemanticModel.Compilation;
        var mcpMethodType = compilation.GetTypeByMetadataName(McpToolAttributeMetadataName);
        var descriptionType = compilation.GetTypeByMetadataName(DescriptionAttributeMetadataName);
        foreach (var attr in ctx.Attributes)
            if (TryCreateModel(type, compilation, attr, mcpMethodType, descriptionType, SymbolDisplayFormat.FullyQualifiedFormat,
                    report, ct, out var model)
                && model is not null)
                return model;

        return null;
    }

    private static bool TryCreateModel(
        INamedTypeSymbol type,
        Compilation compilation,
        AttributeData attr,
        INamedTypeSymbol? mcpMethodType,
        INamedTypeSymbol? descriptionType,
        SymbolDisplayFormat fmt,
        Action<DiagnosticInfo>? report,
        CancellationToken ct,
        out Model? model) {
        model = null;

        // [Operation] has two ctors: the parameterless one (name inferred) and [Operation(string name)] (explicit).
        var explicitName = attr.ConstructorArguments.Length > 0
            ? attr.ConstructorArguments[0].Value as string
            : null;
        var isNameInferred = string.IsNullOrEmpty(explicitName);
        var operationName = isNameInferred ? InferOperationName(type.Name) : explicitName!;

        ct.ThrowIfCancellationRequested();
        // A streamed file and a stream cannot cross a JSON surface: such an operation is carried by its route or by the
        // host's mapping, and is no operation of the transports that route by name.
        if (WhyNotCarriedByName(type) is { } why) {
            if (ReadMcpMethod(type, mcpMethodType).HasMcpMethod)
                report?.Invoke(DiagnosticInfo.Create(
                    McpCustomizationIgnored,
                    (Location?)null,
                    type.ToDisplayString(),
                    operationName,
                    $"it {Describe(why)}, which MCP cannot carry; remove [McpTool]"));
            if (TransportsArgument(attr) is { } written && (written & AllTransports) != 0)
                report?.Invoke(DiagnosticInfo.Create(
                    NotCarriedByName,
                    attr.ApplicationSyntaxReference?.GetSyntax(ct).GetLocation() ?? type.Locations.FirstOrDefault(),
                    type.ToDisplayString(),
                    Describe(why),
                    why == NotCarriedReason.StreamedFile
                        ? ". To offer it there, respond with ElarionFile (small files) or a pending blob the client downloads "
                          + "(large files)"
                        : string.Empty));
            return false;
        }

        if (!HandlerShape.TryResolve(type, out var requestType, out var responseInner, out _)) {
            report?.Invoke(DiagnosticInfo.Create(
                MissingHandlerShape, type.Locations.FirstOrDefault(), type.ToDisplayString()));
            return false;
        }

        var (onRpc, onMcp, onConnection, onAgent) = ReadTransports(attr, type);

        var (toolName, hasMcpMethod) = ReadMcpMethod(type, mcpMethodType);
        if (hasMcpMethod && !onMcp)
            report?.Invoke(DiagnosticInfo.Create(
                McpCustomizationIgnored,
                (Location?)null,
                type.ToDisplayString(),
                operationName,
                "its [Operation] transports exclude MCP; remove [McpTool] or include OperationTransports.Mcp"));

        var description = GetDescription(type, descriptionType);
        var parameters = CollectParameterDescriptions(requestType, descriptionType);
        var isIdempotent = HasIdempotentAttribute(type);
        var errors = ErrorContractDiscovery.Collect(type, requestType, compilation, isIdempotent, report, responseInner);
        if (report is not null) {
            ErrorContractDiscovery.VerifyResponseContract(type, responseInner, report);
            // The schema describes the request only where a client reads it: the operation wire and MCP.
            if (onRpc || onMcp)
                RequestMemberDefaults.VerifyRequestContract(type, requestType, report);
        }

        model = new Model(
            operationName,
            type.ContainingNamespace?.ToDisplayString() ?? string.Empty,
            requestType.ToDisplayString(fmt),
            responseInner.ToDisplayString(fmt),
            toolName,
            onRpc,
            onMcp,
            onConnection,
            description,
            parameters,
            isNameInferred,
            isIdempotent,
            errors,
            ModuleScanner.BuildMetadataName(type),
            ReadClientMetadata(type, requestType, compilation),
            ReadResources(type, requestType, report),
            onAgent,
            onRpc ? RequestLimitsDiscovery.ReadMaxBytes(type) : null,
            RateLimitDiscovery.ReadPolicy(type),
            ReadAliases(attr));
        return true;
    }

    // Without an empty one and without a repeated one; the bus finds a name whatever its case.
    private static EquatableArray<string> ReadAliases(AttributeData operation) {
        foreach (var named in operation.NamedArguments)
            if (named.Key == "Aliases" && named.Value is { Kind: TypedConstantKind.Array, IsNull: false })
                return named.Value.Values.Select(static alias => alias.Value as string)
                    .Where(static alias => !string.IsNullOrWhiteSpace(alias))
                    .Select(static alias => alias!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToEquatableArray();

        return default;
    }

    /// <summary>
    /// The contract of an <c>[HttpEndpoint]</c> handler: a model that nothing registers, carrying the name the handler has
    /// as an operation, its errors and its client metadata. Its route documents the errors (ADR-0235), and for a handler
    /// the operation wire does not serve it is also the client contract (ADR-0219). <see cref="Model.OnRpc"/> says whether
    /// the operation wire serves the handler; the operation pass verifies such a handler's declarations, otherwise they
    /// are verified here, because the schema exports them too.
    /// </summary>
    public static Model CreateEndpointContract(
        INamedTypeSymbol type,
        Compilation compilation,
        INamedTypeSymbol requestType,
        ITypeSymbol responseInner,
        SymbolDisplayFormat fmt,
        Action<DiagnosticInfo>? report) {
        var isOperation = false;
        var onRpc = false;
        var aliases = default(EquatableArray<string>);
        foreach (var attribute in type.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == OperationAttributeMetadataName) {
                isOperation = true;
                onRpc |= ReadTransports(attribute, type).OnRpc;
                aliases = ReadAliases(attribute);
            }

        // The manifest's operation pass already reports the declarations of an operation it registers; one that answers a
        // streamed file it leaves to its route.
        var ownReport = isOperation && WhyNotCarriedByName(type) is null ? null : report;
        var isIdempotent = HasIdempotentAttribute(type);
        var errors = ErrorContractDiscovery.Collect(type, requestType, compilation, isIdempotent, ownReport, responseInner);
        if (ownReport is not null) {
            ErrorContractDiscovery.VerifyResponseContract(type, responseInner, ownReport);
            RequestMemberDefaults.VerifyRequestContract(type, requestType, ownReport);
        }

        var explicitName = OperationDefaults.ExplicitName(type);
        return new Model(
            explicitName ?? InferOperationName(type.Name),
            type.ContainingNamespace?.ToDisplayString() ?? string.Empty,
            requestType.ToDisplayString(fmt),
            responseInner.ToDisplayString(fmt),
            null,
            onRpc,
            false,
            false,
            null,
            EquatableArray<ParameterDescription>.Empty,
            explicitName is null,
            isIdempotent,
            errors,
            ModuleScanner.BuildMetadataName(type),
            ReadClientMetadata(type, requestType, compilation),
            RateLimit: RateLimitDiscovery.ReadPolicy(type),
            Aliases: aliases);
    }

    private const string ReadsAttributeMetadataName = "Elarion.Abstractions.ReadsAttribute";
    private const string WritesAttributeMetadataName = "Elarion.Abstractions.WritesAttribute";

    /// <summary>
    /// Reads <c>[Reads]</c>/<c>[Writes]</c> (ADR-0124). Only the attribute that matches the request kind counts — a
    /// query reads, anything else writes; the other one is reported (<see cref="ResourceDeclarationOnWrongKind"/>)
    /// and ignored.
    /// </summary>
    internal static ResourceDeclaration ReadResources(
        INamedTypeSymbol type, ITypeSymbol requestType, Action<DiagnosticInfo>? report) {
        var isQuery = requestType is INamedTypeSymbol named && HandlerShape.Implements(named, "Elarion.Abstractions.IQuery");
        var expected = isQuery ? ReadsAttributeMetadataName : WritesAttributeMetadataName;
        var other = isQuery ? WritesAttributeMetadataName : ReadsAttributeMetadataName;
        foreach (var attribute in type.GetAttributes()) {
            var name = attribute.AttributeClass?.ToDisplayString();
            if (name == other) {
                report?.Invoke(DiagnosticInfo.Create(
                    ResourceDeclarationOnWrongKind,
                    attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? type.Locations.FirstOrDefault(),
                    type.ToDisplayString(),
                    isQuery ? "Writes" : "Reads",
                    isQuery ? "a query" : "not a query"));
                continue;
            }

            if (name != expected)
                continue;

            var declared = new SortedSet<string>(StringComparer.Ordinal);
            if (attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Kind == TypedConstantKind.Array)
                foreach (var value in attribute.ConstructorArguments[0].Values)
                    if (value.Value is string { Length: > 0 } resource)
                        declared.Add(resource);

            var includeNameResource = true;
            foreach (var argument in attribute.NamedArguments)
                if (argument is { Key: "IncludeNameResource", Value.Value: bool include })
                    includeNameResource = include;

            return new ResourceDeclaration(isQuery, includeNameResource, declared.ToEquatableArray(), true);
        }

        return ResourceDeclaration.Default(isQuery);
    }

    private static bool HasIdempotentAttribute(INamedTypeSymbol type) {
        foreach (var attr in type.GetAttributes())
            if (attr.AttributeClass?.ToDisplayString() == "Elarion.Abstractions.Idempotency.IdempotentAttribute")
                return true;

        return false;
    }

    /// <summary>
    /// Infers the operation part of a name from a handler type name: strip a trailing
    /// Handler/Command/Query/Request, then camel-case the first character (CreateClient -> createClient).
    /// The caller prepends the owning module (e.g. clients.createClient).
    /// </summary>
    public static string InferOperationName(string typeName) {
        var name = typeName;
        foreach (var suffix in OperationNameSuffixes)
            if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal)) {
                name = name.Substring(0, name.Length - suffix.Length);
                break;
            }

        if (name.Length == 0)
            name = typeName;

        return char.IsUpper(name[0]) ? char.ToLowerInvariant(name[0]) + name.Substring(1) : name;
    }

    /// <summary>
    /// Camel-cases a module name for use as a wire-name prefix ("Clients" -&gt; "clients"), the counterpart of
    /// <see cref="InferOperationName"/> when composing "{module}.{operation}".
    /// </summary>
    public static string CamelCaseModule(string moduleName) {
        return moduleName.Length > 0 && char.IsUpper(moduleName[0])
            ? char.ToLowerInvariant(moduleName[0]) + moduleName.Substring(1)
            : moduleName;
    }

    // OperationTransports flags: None = 0, Rpc = 1, Mcp = 2, Connection = 4, Agent = 8, All = 15 (default when the named
    // argument is absent). A constant baked by an older Elarion (All = 3 or 7) decodes without the later surfaces —
    // correct: that compilation never opted into them.
    internal const int AllTransports = 1 | 2 | 4 | 8;

    /// <summary>Why no transport that routes by name can carry a handler (<see cref="WhyNotCarriedByName"/>).</summary>
    internal enum NotCarriedReason {
        /// <summary>It answers <c>ElarionStreamedFile</c>.</summary>
        StreamedFile,

        /// <summary>It is a stream handler.</summary>
        Stream
    }

    /// <summary>The reason as ELRPC005 and the ignored-MCP warning say it, after "it".</summary>
    internal static string Describe(NotCarriedReason reason) {
        return reason == NotCarriedReason.StreamedFile ? "responds with ElarionStreamedFile" : "is a stream handler";
    }

    /// <summary>The <c>Transports</c> argument written on an <c>[Operation]</c>, or <see langword="null"/> when none is.</summary>
    internal static int? TransportsArgument(AttributeData attr) {
        foreach (var named in attr.NamedArguments)
            if (named.Key == "Transports" && named.Value.Value is int value)
                return value;

        return null;
    }

    /// <summary>
    /// Why no transport that routes by name can carry the handler (<see cref="Describe"/> says it as ELRPC005 does): it
    /// answers <c>ElarionStreamedFile</c>, or it is a stream handler. <see langword="null"/> for a handler they can carry.
    /// </summary>
    internal static NotCarriedReason? WhyNotCarriedByName(INamedTypeSymbol type) {
        if (HandlerShape.FindHandlerInterface(type) is null)
            return HandlerShape.FindStreamHandlerInterface(type) is null ? null : NotCarriedReason.Stream;

        return HandlerShape.TryResolve(type, out _, out var responseInner, out _)
               && responseInner.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
               == ElarionGeneratorConventions.StreamedFileResponseTypeFqn
            ? NotCarriedReason.StreamedFile
            : null;
    }

    /// <summary>
    /// The transports that route by name and carry the handler of an <c>[Operation]</c> (spec 0086, FR-006, FR-008): its
    /// <c>Transports</c>, <c>All</c> when the argument is not written, and none for a handler they cannot carry (see
    /// <see cref="WhyNotCarriedByName"/>). Every generator and analyzer that asks whether an operation is on one of these
    /// transports asks this.
    /// </summary>
    internal static int CarriedTransports(AttributeData attr, INamedTypeSymbol type) {
        return WhyNotCarriedByName(type) is null ? TransportsArgument(attr) ?? AllTransports : 0;
    }

    /// <summary><see cref="CarriedTransports"/> as one flag per transport.</summary>
    internal static (bool OnRpc, bool OnMcp, bool OnConnection, bool OnAgent) ReadTransports(
        AttributeData attr, INamedTypeSymbol type) {
        var transports = CarriedTransports(attr, type);
        return ((transports & 1) != 0, (transports & 2) != 0, (transports & 4) != 0, (transports & 8) != 0);
    }

    private static (string? ToolName, bool HasMcpMethod) ReadMcpMethod(INamedTypeSymbol type,
        INamedTypeSymbol? mcpMethodType) {
        if (mcpMethodType is null)
            return (null, false);

        foreach (var attr in type.GetAttributes()) {
            if (!SymbolEqualityComparer.Default.Equals(attr.AttributeClass, mcpMethodType))
                continue;

            foreach (var named in attr.NamedArguments)
                if (named.Key == "ToolName" && named.Value.Value is string name && name.Length > 0)
                    return (name, true);

            return (null, true);
        }

        return (null, false);
    }

    private static string? GetDescription(ISymbol symbol, INamedTypeSymbol? descriptionType) {
        if (descriptionType is null)
            return null;

        foreach (var attr in symbol.GetAttributes()) {
            if (!SymbolEqualityComparer.Default.Equals(attr.AttributeClass, descriptionType))
                continue;
            if (attr.ConstructorArguments.Length == 0)
                continue;

            return attr.ConstructorArguments[0].Value as string is { Length: > 0 } value ? value : null;
        }

        return null;
    }

    private static EquatableArray<ParameterDescription> CollectParameterDescriptions(
        INamedTypeSymbol requestType,
        INamedTypeSymbol? descriptionType) {
        if (descriptionType is null)
            return EquatableArray<ParameterDescription>.Empty;

        var byParameterName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var ctor in requestType.InstanceConstructors) {
            if (ctor.Parameters.Length == 1 &&
                SymbolEqualityComparer.Default.Equals(ctor.Parameters[0].Type, requestType))
                continue;

            foreach (var parameter in ctor.Parameters)
                if (GetDescription(parameter, descriptionType) is { } desc)
                    byParameterName[parameter.Name] = desc;
        }

        var result = new List<ParameterDescription>();
        foreach (var member in requestType.GetMembers()) {
            if (member is not IPropertySymbol property ||
                property.IsStatic ||
                property.IsIndexer ||
                property.DeclaredAccessibility != Accessibility.Public)
                continue;

            var description = GetDescription(property, descriptionType)
                              ?? (byParameterName.TryGetValue(property.Name, out var fromParameter)
                                  ? fromParameter
                                  : null);

            if (description is not null)
                result.Add(new ParameterDescription(property.Name, description));
        }

        return result.ToEquatableArray();
    }

    private static string Literal(string value) {
        return SymbolDisplay.FormatLiteral(value, true);
    }
}
