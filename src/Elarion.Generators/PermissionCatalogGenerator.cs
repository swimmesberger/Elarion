using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Generates the permission catalog from every <c>[RequirePermission(resource, verb)]</c>/<c>[RequireRole("…")]</c>
/// on a handler and from the permission each operation requires by default, its own name (ADR-0141). Each permission
/// of a handler is also grouped by the kind of its operation — <c>Queries</c> or <c>Commands</c> — so "may read
/// everything" or "may write invoices" is one grant. Two surfaces, both with zero central-list maintenance:
/// <list type="bullet">
/// <item>the runtime <c>IPermissionCatalog</c> — one <c>PermissionCatalogModule</c> per module registered through
/// the module's gated <c>ConfigureDefaultServices</c> (cross-assembly via DI);</item>
/// <item>the compile-time <c>ElarionPermissions</c> static (<c>All</c>/<c>Roles</c>/<c>Queries</c>/<c>Commands</c>/
/// <c>ByModule</c>/<c>ByResource</c>/<c>ByVerb</c> + typed accessors, each resource with its own <c>Queries</c> and
/// <c>Commands</c>), emitted into the assembly's root namespace and aggregated cross-assembly from the Elarion manifest,
/// so static role policy can grant by resource, verb or kind (the Kubernetes-RBAC axes).</item>
/// </list>
/// <para>Runs wherever generation is on (ADR-0152).</para>
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class PermissionCatalogGenerator : IIncrementalGenerator {

    private const string PermissionCatalogModuleFqn =
        "global::Elarion.Abstractions.Authorization.PermissionCatalogModule";

    private const string PermissionCatalogEntryFqn =
        "global::Elarion.Abstractions.Authorization.PermissionCatalogEntry";

    private const string ReadOnlyListFqn = "global::System.Collections.Generic.IReadOnlyList<string>";

    private static readonly DiagnosticDescriptor RequirementNotInModule = new(
        "ELPERM001",
        "Authorization requirement is not in any module",
        "Handler '{0}' declares authorization requirements but is not under any [AppModule] namespace, so they "
        + "are not added to the runtime permission catalog; move it under a module",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Warning,
        true);

    private static readonly DiagnosticDescriptor DuplicateTypedAccessor = new(
        "ELPERM002",
        "Permission produces a duplicate typed accessor",
        "Permissions '{0}' and '{1}' map to the same ElarionPermissions accessor '{2}'; the second is omitted from "
        + "the typed accessors (both remain in ElarionPermissions.All)",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Warning,
        true);

    private const string PermissionSetEntryFqn =
        "global::Elarion.Abstractions.Authorization.PermissionSetEntry";

    private static readonly DiagnosticDescriptor SetListsForeignPermission = new(
        "ELAUTH012",
        "Permission set lists a permission its module does not declare",
        "Permission set '{0}' lists '{1}', which module '{2}' does not declare; a set lists only its own module's "
        + "permissions, those its operations require and those it declares with [DeclarePermission]",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidPermissionSet = new(
        "ELAUTH013",
        "Permission set is invalid",
        "Permission set '{0}' is invalid: {1}",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor PermissionInNoSet = new(
        "ELAUTH014",
        "Permission is in none of its module's permission sets",
        "Permission '{0}' of module '{1}' is in none of the module's permission sets, so a host that grants the "
        + "module's sets cannot grant it; add it to the set of the task that needs it",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Warning,
        true);

    private static readonly DiagnosticDescriptor RoleRequiredInModule = new(
        "ELAUTH015",
        "Handler in a module requires a role",
        "Handler '{0}' in module '{1}' requires the role '{2}'; a module does not know the application's roles, so "
        + "require a permission and let the host grant it, or a permission set holding it, to the role",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Warning,
        true);

    private static readonly DiagnosticDescriptor PermissionWithColon = new(
        "ELAUTH016",
        "Permission name contains a colon",
        "Permission '{0}' contains a colon, which marks the id of a permission set; rename it",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Error,
        true);

    private static class TrackingNames {
        public const string Permissions = "PermissionCatalogPermissions";
        public const string Roles = "PermissionCatalogRoles";
        public const string PermissionSets = "PermissionCatalogPermissionSets";
        public const string PerModule = "PermissionCatalogPerModule";
        public const string Static = "PermissionCatalogStatic";
    }

    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var required = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                PermissionDiscovery.RequirePermissionAttributeMetadataName,
                static (node, _) => PermissionDiscovery.IsTypeCarrier(node),
                static (ctx, _) => PermissionDiscovery.ReadPermissions(ctx))
            .Where(static guard => guard is not null)
            .Select(static (guard, _) => guard!)
            .Collect();

        // [DeclarePermission] contributes the same (resource, verb) entry without gating anything, so a permission
        // that only a row-level rule reads is still in the catalog that role policy grants from.
        var declared = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                PermissionDiscovery.DeclarePermissionAttributeMetadataName,
                static (node, _) => PermissionDiscovery.IsTypeCarrier(node),
                static (ctx, _) => PermissionDiscovery.ReadPermissions(ctx))
            .Where(static guard => guard is not null)
            .Select(static (guard, _) => guard!)
            .Collect();

        var modules = ModuleProviders.CollectModules(context);

        // The permission each operation requires by default (ADR-0141), resolved against the current compilation by the
        // rule the handler registration generator enforces.
        var operationPermissions = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
                static (ctx, ct) => HandlerCandidates.Identify(ctx, ct))
            .Where(static candidate => candidate is not null)
            .Collect()
            .Select(static (candidates, _) => HandlerCandidates.FlattenSortedDistinct(candidates))
            .Combine(modules)
            .Combine(context.CompilationProvider)
            .Select(static (source, ct) => PermissionDiscovery.ResolveOperationPermissions(
                source.Left.Left, source.Left.Right, source.Right, ct));

        var permissions = required.Combine(declared).Combine(operationPermissions)
            .Select(static (pair, _) =>
                pair.Left.Left.AddRange(pair.Left.Right).AddRange(pair.Right.AsImmutableArray).ToEquatableArray())
            .WithTrackingName(TrackingNames.Permissions);

        var roles = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                PermissionDiscovery.RequireRoleAttributeMetadataName,
                static (node, _) => PermissionDiscovery.IsTypeCarrier(node),
                static (ctx, _) => PermissionDiscovery.ReadRoles(ctx))
            .Where(static guard => guard is not null)
            .Select(static (guard, _) => guard!)
            .Collect()
            .WithTrackingName(TrackingNames.Roles);

        var permissionSets = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                PermissionDiscovery.PermissionSetAttributeMetadataName,
                static (node, _) => PermissionDiscovery.IsTypeCarrier(node),
                static (ctx, _) => PermissionDiscovery.ReadPermissionSets(ctx))
            .Where(static carrier => carrier is not null)
            .Select(static (carrier, _) => carrier!)
            .Collect()
            .WithTrackingName(TrackingNames.PermissionSets);

        var trigger = ModuleProviders.GenerationEnabled(context);

        // Runtime catalog: per-module DI registrations wired into ConfigureDefaultServices (current assembly only;
        // referenced assemblies register their own).
        var perModule = permissions.Combine(roles).Combine(modules).Combine(permissionSets).Combine(trigger)
            .WithTrackingName(TrackingNames.PerModule);
        context.RegisterSourceOutput(perModule, static (spc, source) => {
            var ((((permissionGuards, roleGuards), moduleList), setCarriers), hasTrigger) = source;
            if (hasTrigger)
                EmitPerModule(spc, permissionGuards, roleGuards, moduleList, setCarriers);
        });

        // Compile-time ElarionPermissions static: aggregates this assembly's requirements with referenced
        // assemblies' via the Elarion manifest, emitted into the root namespace for static role policy to reference.
        var manifests = context.MetadataReferencesProvider
            .Select(static (reference, ct) => ElarionManifestReader.Read(reference, ct))
            .Collect();
        // The handler-registration generator references these accessors from its own output under the same root
        // namespace ([VisibleWith(ElarionPermissions.X.Y)] in this compilation), so both read it from one provider.
        var rootNamespace = ModuleProviders.RootNamespace(context);

        var staticInput = permissions.Combine(roles).Combine(modules).Combine(manifests).Combine(rootNamespace)
            .Combine(permissionSets).Combine(trigger).Combine(HostOptIns.Collect(context))
            .WithTrackingName(TrackingNames.Static);
        context.RegisterSourceOutput(staticInput, static (spc, source) => {
            var (((((((permissionGuards, roleGuards), moduleList), manifestList), ns), setCarriers), hasTrigger), optIns) =
                source;
            if (!hasTrigger)
                return;

            // What a host may grant is what it composes: naming the sets of a module it did not opt into does not compile.
            manifestList = optIns.Compose(manifestList, OwnModules(moduleList));

            EmitStatic(spc, permissionGuards, roleGuards, moduleList, manifestList, ns);
            EmitPermissionSetsStatic(spc, setCarriers, moduleList, manifestList, ns);
        });
    }

    private static IEnumerable<string> OwnModules(EquatableArray<ModuleScanner.Module> modules) {
        return modules.Where(static module => !module.IsPart).Select(static module => module.Name);
    }

    // --- Runtime catalog (per-module DI) ---

    private static void EmitPerModule(
        SourceProductionContext spc,
        ImmutableArray<PermissionDiscovery.PermissionGuard> permissions,
        ImmutableArray<PermissionDiscovery.RoleGuard> roles,
        EquatableArray<ModuleScanner.Module> modules,
        ImmutableArray<PermissionDiscovery.PermissionSetCarrier> setCarriers) {
        var modulePermissions = modules.ToDictionary(
            module => module,
            _ => new SortedDictionary<string, PermissionDiscovery.PermissionValue>(StringComparer.Ordinal));
        var moduleRoles = modules.ToDictionary(module => module, _ => new SortedSet<string>(StringComparer.Ordinal));
        var moduleQueries = modules.ToDictionary(module => module, _ => new SortedSet<string>(StringComparer.Ordinal));
        var moduleCommands = modules.ToDictionary(module => module, _ => new SortedSet<string>(StringComparer.Ordinal));
        var reportedUnmatched = new HashSet<string>(StringComparer.Ordinal);

        foreach (var guard in permissions) {
            var module = FindBestModule(guard.Namespace, modules);
            if (module is null) {
                // An operation outside every module is already reported where it is mapped (ELRPC001); its implicit
                // permission stays in ElarionPermissions, just not in a module's runtime entry.
                if (!guard.IsImplicit)
                    ReportUnmatched(spc, reportedUnmatched, guard.HandlerFqn, guard.Location);
                continue;
            }

            foreach (var value in guard.Values) {
                if (value.Permission.IndexOf(':') >= 0 && !guard.IsImplicit)
                    spc.ReportDiagnostic(
                        DiagnosticInfo.Create(PermissionWithColon, guard.Location, value.Permission).ToDiagnostic());
                modulePermissions[module][value.Permission] = value;
                if (guard.Kind == OperationDefaults.Kind.Query)
                    moduleQueries[module].Add(value.Permission);
                else if (guard.Kind == OperationDefaults.Kind.Command)
                    moduleCommands[module].Add(value.Permission);
            }
        }

        foreach (var guard in roles) {
            var module = FindBestModule(guard.Namespace, modules);
            if (module is null) {
                ReportUnmatched(spc, reportedUnmatched, guard.HandlerFqn, guard.Location);
                continue;
            }

            foreach (var value in guard.Values) {
                moduleRoles[module].Add(value);
                // A module does not know the application's roles (ADR-0217): it requires permissions, which the host
                // grants to its roles.
                spc.ReportDiagnostic(DiagnosticInfo.Create(
                    RoleRequiredInModule, guard.Location, guard.HandlerFqn, module.Name, value).ToDiagnostic());
            }
        }

        var moduleSets = CheckPermissionSets(spc, setCarriers, modules, modulePermissions);

        foreach (var module in modules.OrderBy(module => module.Name, StringComparer.Ordinal)) {
            var perms = modulePermissions[module];
            var roleNames = moduleRoles[module];
            if (perms.Count == 0 && roleNames.Count == 0)
                continue;

            EmitModuleRegistration(
                spc, module, perms.Values, roleNames, moduleQueries[module], moduleCommands[module],
                moduleSets.TryGetValue(module.Name, out var sets) ? sets : []);
        }
    }

    // The sets each module of this assembly declares, checked against the module's permissions: a set on a type that
    // declares no module, an invalid name, an empty set or a second set of one name is ELAUTH013, a permission the module
    // does not declare ELAUTH012, and a permission of a module with sets that no set holds ELAUTH014. A module split
    // into parts (ADR-0140) is checked against what its declaring assembly sees; a part's permission a set lists is
    // declared there with [DeclarePermission].
    private static Dictionary<string, List<PermissionDiscovery.PermissionSetValue>> CheckPermissionSets(
        SourceProductionContext spc,
        ImmutableArray<PermissionDiscovery.PermissionSetCarrier> carriers,
        EquatableArray<ModuleScanner.Module> modules,
        Dictionary<ModuleScanner.Module, SortedDictionary<string, PermissionDiscovery.PermissionValue>> permissions) {
        var result = new Dictionary<string, List<PermissionDiscovery.PermissionSetValue>>(StringComparer.Ordinal);
        foreach (var carrier in carriers.OrderBy(static c => c.TypeName, StringComparer.Ordinal)) {
            var module = carrier.ModuleName is null
                ? null
                : modules.FirstOrDefault(m => !m.IsPart && m.Name == carrier.ModuleName);
            if (module is null) {
                foreach (var set in carrier.Sets)
                    spc.ReportDiagnostic(DiagnosticInfo.Create(
                        InvalidPermissionSet, set.Location, set.Name,
                        $"'{carrier.TypeName}' declares no module; declare a set on the class that carries [AppModule]")
                        .ToDiagnostic());
                continue;
            }

            var declared = permissions[module];
            var names = new HashSet<string>(StringComparer.Ordinal);
            var valid = new List<PermissionDiscovery.PermissionSetValue>();
            var covered = new HashSet<string>(StringComparer.Ordinal);
            foreach (var set in carrier.Sets) {
                var id = PermissionDiscovery.SetId(module.Name, set.Name);
                string? problem = null;
                if (!PermissionDiscovery.IsValidSetName(set.Name))
                    problem = "its name is not a camel-case identifier (a lowercase letter, then letters and digits)";
                else if (set.Permissions.IsEmpty)
                    problem = "it lists no permission";
                else if (!names.Add(set.Name))
                    problem = $"module '{module.Name}' declares another set named '{set.Name}'";
                if (problem is not null) {
                    spc.ReportDiagnostic(
                        DiagnosticInfo.Create(InvalidPermissionSet, set.Location, id, problem).ToDiagnostic());
                    continue;
                }

                var foreign = false;
                foreach (var permission in set.Permissions) {
                    covered.Add(permission);
                    if (declared.ContainsKey(permission))
                        continue;

                    foreign = true;
                    spc.ReportDiagnostic(DiagnosticInfo.Create(
                        SetListsForeignPermission, set.Location, id, permission, module.Name).ToDiagnostic());
                }

                if (!foreign)
                    valid.Add(set);
            }

            foreach (var permission in declared.Keys)
                if (!covered.Contains(permission))
                    spc.ReportDiagnostic(DiagnosticInfo.Create(
                        PermissionInNoSet, carrier.Location, permission, module.Name).ToDiagnostic());

            if (valid.Count > 0)
                result[module.Name] = valid;
        }

        return result;
    }

    private static void ReportUnmatched(
        SourceProductionContext spc, HashSet<string> reported, string handlerFqn, LocationInfo location) {
        if (reported.Add(handlerFqn))
            spc.ReportDiagnostic(DiagnosticInfo.Create(RequirementNotInModule, location, handlerFqn).ToDiagnostic());
    }

    private static void EmitModuleRegistration(
        SourceProductionContext spc,
        ModuleScanner.Module module,
        IEnumerable<PermissionDiscovery.PermissionValue> permissions,
        SortedSet<string> roles,
        SortedSet<string> queries,
        SortedSet<string> commands,
        IReadOnlyList<PermissionDiscovery.PermissionSetValue> sets) {
        var moduleName = module.Name;

        var sb = new StringBuilder();
        sb.AppendLine("using Elarion.Abstractions.Authorization;");
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine();
        if (module.Namespace.Length > 0) {
            sb.AppendLine($"namespace {module.Namespace};");
            sb.AppendLine();
        }

        sb.AppendLine("/// <summary>");
        sb.AppendLine($"/// Extension methods for contributing the {moduleName} module's permission catalog.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine($"public static class {moduleName}PermissionCatalogExtensions");
        sb.AppendLine("{");
        sb.AppendLine("    /// <summary>");
        sb.AppendLine(
            $"    /// Registers the {moduleName} module's permissions and roles as a PermissionCatalogModule.");
        sb.AppendLine("    /// </summary>");
        sb.AppendLine($"    public static IServiceCollection Add{moduleName}Permissions(");
        sb.AppendLine("        this IServiceCollection services)");
        sb.AppendLine("    {");
        sb.AppendLine($"        services.AddSingleton(new {PermissionCatalogModuleFqn}");
        sb.AppendLine("        {");
        sb.AppendLine($"            Module = {Literal(moduleName)},");
        sb.AppendLine($"            Permissions = new {PermissionCatalogEntryFqn}[]");
        sb.AppendLine("            {");
        foreach (var value in permissions)
            sb.AppendLine(
                $"                new {PermissionCatalogEntryFqn} {{ Permission = {Literal(value.Permission)}, Resource = {Literal(value.Resource)}, Verb = {Literal(value.Verb)} }},");
        sb.AppendLine("            },");
        sb.AppendLine($"            Roles = {StringArrayLiteral(roles)},");
        sb.AppendLine($"            Queries = {StringArrayLiteral(queries)},");
        sb.AppendLine($"            Commands = {StringArrayLiteral(commands)},");
        if (sets.Count > 0) {
            sb.AppendLine($"            PermissionSets = new {PermissionSetEntryFqn}[]");
            sb.AppendLine("            {");
            foreach (var set in sets.OrderBy(static set => set.Name, StringComparer.Ordinal)) {
                var description = set.Description is null ? "null" : Literal(set.Description);
                var setPermissions = new SortedSet<string>(set.Permissions, StringComparer.Ordinal);
                sb.AppendLine(
                    $"                new {PermissionSetEntryFqn} {{ Id = {Literal(PermissionDiscovery.SetId(moduleName, set.Name))}, Module = {Literal(moduleName)}, Name = {Literal(set.Name)}, Label = {Literal(set.Label)}, Description = {description}, Permissions = {StringArrayLiteral(setPermissions)} }},");
            }

            sb.AppendLine("            },");
        }

        sb.AppendLine("        });");
        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
        sb.AppendLine("}");

        spc.AddSource(
            $"{moduleName}PermissionCatalogExtensions.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));

        var nsPrefix = module.Namespace.Length > 0 ? $"global::{module.Namespace}." : "global::";
        ModuleDefaultsEmitter.EmitFiller(
            spc,
            module.Namespace,
            module.TypeName,
            ModuleDefaultsEmitter.AddPermissionsMethod,
            "Permissions",
            $"{nsPrefix}{moduleName}PermissionCatalogExtensions.Add{moduleName}Permissions(services);");
    }

    // --- Compile-time ElarionPermissions static ---

    private sealed record ResolvedPermission(
        string Resource, string Verb, string Permission, string? Module, OperationDefaults.Kind? Kind);

    private static void EmitStatic(
        SourceProductionContext spc,
        ImmutableArray<PermissionDiscovery.PermissionGuard> permissions,
        ImmutableArray<PermissionDiscovery.RoleGuard> roles,
        EquatableArray<ModuleScanner.Module> currentModules,
        ImmutableArray<ManifestReadResult> manifests,
        string targetNamespace) {
        foreach (var result in manifests)
            if (result.Diagnostic is { } manifestDiagnostic)
                spc.ReportDiagnostic(manifestDiagnostic.ToDiagnostic());

        var manifest = ElarionManifest.Data.Combine(manifests.Select(static r => r.Data));

        // Every requirement (this assembly via syntax, referenced assemblies via manifest), resolved to its module
        // inside the assembly that declares it (ADR-0140): namespaces never match across assemblies.
        var resolved = new List<ResolvedPermission>();
        foreach (var guard in permissions)
        foreach (var value in guard.Values)
            resolved.Add(new ResolvedPermission(
                value.Resource, value.Verb, value.Permission, FindBestModule(guard.Namespace, currentModules)?.Name,
                guard.Kind));
        foreach (var result in manifests)
        foreach (var permission in result.Data.Permissions)
            resolved.Add(new ResolvedPermission(
                permission.Resource,
                permission.Verb,
                PermissionDiscovery.Compose(permission.Resource, permission.Verb),
                result.Data.OwnerOf(permission.Namespace),
                permission.Kind));

        var roleSet = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var guard in roles)
        foreach (var value in guard.Values)
            roleSet.Add(value);
        foreach (var role in manifest.Roles)
            roleSet.Add(role.Value);

        if (resolved.Count == 0 && roleSet.Count == 0)
            return;

        var all = new SortedSet<string>(resolved.Select(p => p.Permission), StringComparer.Ordinal);
        var byModule = GroupBy(resolved, p => p.Module);
        var byResource = GroupBy(resolved, p => p.Resource.Length == 0 ? null : p.Resource);
        var queries = Of(resolved, OperationDefaults.Kind.Query);
        var commands = Of(resolved, OperationDefaults.Kind.Command);
        var byVerb = GroupBy(resolved, p => p.Verb);
        var accessors = BuildAccessors(resolved, spc);

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.PermissionCatalogGenerator");
        sb.AppendLine("// Do not edit this file manually.");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();
        if (targetNamespace.Length > 0) {
            sb.AppendLine($"namespace {targetNamespace};");
            sb.AppendLine();
        }

        sb.AppendLine("/// <summary>");
        sb.AppendLine("/// The compile-time catalog of every permission across the application (and referenced module");
        sb.AppendLine("/// assemblies) — the one each operation requires by default, its name, and every [RequirePermission] —");
        sb.AppendLine("/// and every [RequireRole]. Grant from it so the permission lists are never hand-maintained.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine("public static partial class ElarionPermissions");
        sb.AppendLine("{");
        sb.AppendLine("    /// <summary>All distinct permission strings, ordinally sorted.</summary>");
        sb.AppendLine($"    public static {ReadOnlyListFqn} All {{ get; }} = {StringArrayLiteral(all)};");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>All distinct role names, ordinally sorted.</summary>");
        sb.AppendLine($"    public static {ReadOnlyListFqn} Roles {{ get; }} = {StringArrayLiteral(roleSet)};");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>The permissions of every query, ordinally sorted: \"may read everything\".</summary>");
        sb.AppendLine($"    public static {ReadOnlyListFqn} Queries {{ get; }} = {StringArrayLiteral(queries)};");
        sb.AppendLine();
        sb.AppendLine("    /// <summary>The permissions of every command, ordinally sorted: \"may write everything\".</summary>");
        sb.AppendLine($"    public static {ReadOnlyListFqn} Commands {{ get; }} = {StringArrayLiteral(commands)};");
        sb.AppendLine();
        AppendStringMap(sb, "ByModule", "Permissions grouped by owning module.", byModule);
        sb.AppendLine();
        AppendStringMap(sb, "ByResource", "Permissions grouped by resource (Kubernetes \"all verbs on a resource\").",
            byResource);
        sb.AppendLine();
        AppendStringMap(sb, "ByVerb", "Permissions grouped by verb (Kubernetes \"this verb across all resources\").",
            byVerb);
        AppendAccessors(sb, accessors, resolved);
        sb.AppendLine("}");

        spc.AddSource("ElarionPermissions.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    // The compile-time ElarionPermissionSets static: one nested class per module with a const id per set, across this
    // assembly and referenced module assemblies, so a host grants a set by a name that compiles (ADR-0217).
    private static void EmitPermissionSetsStatic(
        SourceProductionContext spc,
        ImmutableArray<PermissionDiscovery.PermissionSetCarrier> carriers,
        EquatableArray<ModuleScanner.Module> currentModules,
        ImmutableArray<ManifestReadResult> manifests,
        string targetNamespace) {
        var byModule = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);

        void Add(string module, string name, string label) {
            if (!PermissionDiscovery.IsValidSetName(name))
                return;
            if (!byModule.TryGetValue(module, out var sets))
                byModule[module] = sets = new SortedDictionary<string, string>(StringComparer.Ordinal);
            sets[name] = label;
        }

        foreach (var carrier in carriers)
            if (carrier.ModuleName is { } module && currentModules.Any(m => !m.IsPart && m.Name == module))
                foreach (var set in carrier.Sets.Where(static set => !set.Permissions.IsEmpty))
                    Add(module, set.Name, set.Label);
        foreach (var result in manifests)
        foreach (var set in result.Data.PermissionSets)
            Add(set.ModuleName, set.Name, set.Label);

        if (byModule.Count == 0)
            return;

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.PermissionCatalogGenerator");
        sb.AppendLine("// Do not edit this file manually.");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        if (targetNamespace.Length > 0) {
            sb.AppendLine($"namespace {targetNamespace};");
            sb.AppendLine();
        }

        sb.AppendLine("/// <summary>");
        sb.AppendLine("/// The ids of the permission sets the application's modules declare ([PermissionSet]), one class per module:");
        sb.AppendLine("/// grant a set to a role by its id, which the permission checker expands into the set's permissions.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine("public static partial class ElarionPermissionSets");
        sb.AppendLine("{");
        var all = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var module in byModule) {
            var className = Pascal(module.Key);
            if (className.Length == 0 || className is "All" or "ElarionPermissionSets")
                continue;

            sb.AppendLine();
            sb.AppendLine($"    /// <summary>The permission sets of the {module.Key} module.</summary>");
            sb.AppendLine($"    public static class {className}");
            sb.AppendLine("    {");
            foreach (var set in module.Value) {
                var id = PermissionDiscovery.SetId(module.Key, set.Key);
                all.Add(id);
                var member = Pascal(set.Key);
                if (member == className)
                    continue;

                sb.AppendLine($"        /// <summary>{System.Security.SecurityElement.Escape(set.Value)}</summary>");
                sb.AppendLine($"        public const string {member} = {Literal(id)};");
            }

            sb.AppendLine("    }");
        }

        sb.AppendLine();
        sb.AppendLine("    /// <summary>The ids of every permission set, ordinally sorted.</summary>");
        sb.AppendLine($"    public static {ReadOnlyListFqn} All {{ get; }} = {StringArrayLiteral(all)};");
        sb.AppendLine("}");

        spc.AddSource("ElarionPermissionSets.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static SortedSet<string> Of(IEnumerable<ResolvedPermission> permissions, OperationDefaults.Kind kind) {
        return new SortedSet<string>(
            permissions.Where(p => p.Kind == kind).Select(static p => p.Permission), StringComparer.Ordinal);
    }

    private static SortedDictionary<string, SortedSet<string>> GroupBy(
        IEnumerable<ResolvedPermission> permissions, Func<ResolvedPermission, string?> key) {
        var map = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var permission in permissions) {
            var k = key(permission);
            if (k is null)
                continue;
            if (!map.TryGetValue(k, out var set))
                map[k] = set = new SortedSet<string>(StringComparer.Ordinal);
            set.Add(permission.Permission);
        }

        return map;
    }

    private static void AppendStringMap(
        StringBuilder sb, string propertyName, string summary, SortedDictionary<string, SortedSet<string>> map) {
        var dictType =
            $"global::System.Collections.Generic.IReadOnlyDictionary<string, {ReadOnlyListFqn}>";
        var concreteType =
            $"global::System.Collections.Generic.Dictionary<string, {ReadOnlyListFqn}>";
        sb.AppendLine($"    /// <summary>{summary}</summary>");
        sb.AppendLine(
            $"    public static {dictType} {propertyName} {{ get; }} = new {concreteType}(global::System.StringComparer.Ordinal)");
        sb.AppendLine("    {");
        foreach (var pair in map)
            sb.AppendLine($"        [{Literal(pair.Key)}] = {StringArrayLiteral(pair.Value)},");
        sb.AppendLine("    };");
    }

    // --- Typed accessors: resource -> nested class, verb -> const member, plus the resource's Queries/Commands ---

    // The members of ElarionPermissions itself; a resource class of the same name would not compile, so it is left out
    // (its permissions stay in All and in the groups).
    private static readonly HashSet<string> ReservedGroupNames = new(StringComparer.Ordinal) {
        "All", "Roles", "Queries", "Commands", "ByModule", "ByResource", "ByVerb", "ElarionPermissions"
    };

    private static SortedDictionary<string, SortedDictionary<string, string>> BuildAccessors(
        IEnumerable<ResolvedPermission> permissions, SourceProductionContext spc) {
        var groups = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
        var claimed = new Dictionary<string, string>(StringComparer.Ordinal); // "Group.Member" -> permission

        foreach (var permission in permissions.OrderBy(p => p.Permission, StringComparer.Ordinal)) {
            var group = Pascal(permission.Resource);
            var member = Pascal(permission.Verb);
            if (group.Length == 0 || member.Length == 0 || ReservedGroupNames.Contains(group) || member == group)
                continue;

            var path = group + "." + member;
            if (claimed.TryGetValue(path, out var existing)) {
                if (!string.Equals(existing, permission.Permission, StringComparison.Ordinal))
                    spc.ReportDiagnostic(
                        Diagnostic.Create(DuplicateTypedAccessor, Location.None, existing, permission.Permission,
                            path));
                continue;
            }

            claimed[path] = permission.Permission;
            if (!groups.TryGetValue(group, out var members))
                groups[group] = members = new SortedDictionary<string, string>(StringComparer.Ordinal);
            members[member] = permission.Permission;
        }

        return groups;
    }

    private static void AppendAccessors(StringBuilder sb,
        SortedDictionary<string, SortedDictionary<string, string>> groups,
        IReadOnlyList<ResolvedPermission> permissions) {
        foreach (var groupEntry in groups) {
            var inGroup = permissions.Where(p => Pascal(p.Resource) == groupEntry.Key).ToList();
            sb.AppendLine();
            sb.AppendLine($"    /// <summary>Permissions on the '{groupEntry.Key}' resource.</summary>");
            sb.AppendLine($"    public static class {groupEntry.Key}");
            sb.AppendLine("    {");
            foreach (var memberEntry in groupEntry.Value)
                sb.AppendLine($"        public const string {memberEntry.Key} = {Literal(memberEntry.Value)};");
            // A verb named like a group keeps its constant; the group is then left out.
            if (!groupEntry.Value.ContainsKey("Queries")) {
                sb.AppendLine("        /// <summary>The permissions of this resource's queries: \"may read it\".</summary>");
                sb.AppendLine(
                    $"        public static {ReadOnlyListFqn} Queries {{ get; }} = {StringArrayLiteral(Of(inGroup, OperationDefaults.Kind.Query))};");
            }

            if (!groupEntry.Value.ContainsKey("Commands")) {
                sb.AppendLine("        /// <summary>The permissions of this resource's commands: \"may write it\".</summary>");
                sb.AppendLine(
                    $"        public static {ReadOnlyListFqn} Commands {{ get; }} = {StringArrayLiteral(Of(inGroup, OperationDefaults.Kind.Command))};");
            }

            sb.AppendLine("    }");
        }
    }

    private static string Pascal(string segment) {
        var sb = new StringBuilder(segment.Length);
        var upperNext = true;
        foreach (var ch in segment)
            if (char.IsLetterOrDigit(ch)) {
                sb.Append(upperNext ? char.ToUpperInvariant(ch) : ch);
                upperNext = false;
            }
            else {
                upperNext = true;
            }

        if (sb.Length > 0 && char.IsDigit(sb[0]))
            sb.Insert(0, '_');
        return sb.ToString();
    }

    // --- Shared helpers ---

    private static ModuleScanner.Module? FindBestModule(string handlerNamespace,
        EquatableArray<ModuleScanner.Module> modules) {
        ModuleScanner.Module? best = null;
        foreach (var module in modules)
            if (ModuleScanner.Contains(module, handlerNamespace) &&
                (best is null || module.Namespace.Length > best.Namespace.Length))
                best = module;

        return best;
    }

    private static string StringArrayLiteral(IEnumerable<string> values) {
        var literals = values.Select(Literal).ToArray();
        return literals.Length == 0
            ? "global::System.Array.Empty<string>()"
            : "new string[] { " + string.Join(", ", literals) + " }";
    }

    private static string Literal(string value) {
        return SymbolDisplay.FormatLiteral(value, true);
    }
}
