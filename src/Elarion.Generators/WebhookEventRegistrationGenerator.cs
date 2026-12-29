using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Registers each record with <c>[WebhookEvent]</c> with its module (spec 0159, FR-001 and FR-002): one <c>WebhookEventType</c> per event,
/// which is what an endpoint can choose from, with the requirements declared on the record.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class WebhookEventRegistrationGenerator : IIncrementalGenerator {
    internal const string WebhookEventInterfaceMetadataName = "Elarion.Abstractions.Webhooks.IWebhookEvent";

    private const string WebhookEventAttributeName = "Elarion.Abstractions.Webhooks.WebhookEventAttribute";
    private const string AuthorizationNamespace = "Elarion.Abstractions.Authorization";
    private const string Authorization = "global::Elarion.Abstractions.Authorization";
    private const string ReservedName = "webhook.test";
    private const int MaxNameLength = 100;

    private static readonly Dictionary<string, string> OtherEvents = new(StringComparer.Ordinal) {
        ["Elarion.Abstractions.Messaging.IDomainEvent"] = "a domain event",
        ["Elarion.Abstractions.Messaging.IIntegrationEvent"] = "an integration event",
        ["Elarion.Abstractions.ClientEvents.IClientEvent"] = "a client event"
    };

    private static readonly DiagnosticDescriptor Invalid = new(
        "ELWHK001",
        "Webhook event cannot be used",
        "Webhook event '{0}' cannot be used: {1}",
        "Elarion.Abstractions.Webhooks",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor DuplicateName = new(
        "ELWHK002",
        "Two webhook events share a name",
        "Webhook event '{0}' has the name '{1}', which another record has too; an endpoint chooses an event by its name, so give each its own",
        "Elarion.Abstractions.Webhooks",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor NotInModule = new(
        "ELWHK003",
        "Webhook event is not in any module",
        "Webhook event '{0}' is under no [AppModule] namespace, so it is not registered and no endpoint can choose it; move it into a module",
        "Elarion.Abstractions.Webhooks",
        DiagnosticSeverity.Warning,
        true);

    private static readonly DiagnosticDescriptor IsAnotherEvent = new(
        "ELWHK004",
        "A webhook event is a type of its own",
        "'{0}' is a webhook event and {1}; what leaves the application must not change with its inside, so declare a record of its own and publish it from a consumer of the other event",
        "Elarion.Abstractions.Webhooks",
        DiagnosticSeverity.Error,
        true);

    // AnyOf holds C# expressions (MemberPermissionDiscovery.ResolveCatalog).
    private sealed record Permission(string Resource, string Verb, EquatableArray<string> AnyOf);

    private sealed record Claim(string Type, EquatableArray<string> Values);

    private sealed record EventInfo(
        string Name,
        string? Description,
        string TypeFqn,
        string Namespace,
        EquatableArray<Permission> Permissions,
        EquatableArray<string> Roles,
        EquatableArray<Claim> Claims,
        EquatableArray<string> Policies,
        LocationInfo Location);

    // A discovered record: a registration model or the diagnostic that rejected it.
    private sealed record EventResult(EventInfo? Event, DiagnosticInfo? Diagnostic);

    private static class TrackingNames {
        public const string Events = "WebhookEvents";
        public const string Combined = "WebhookEventsCombined";
    }

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        // By the interface and not by the attribute, so a record that is published without a name is reported here and not at its first
        // publish.
        var results = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => node is TypeDeclarationSyntax { BaseList: not null },
                static (ctx, _) => CreateResult(ctx))
            .Where(static result => result is not null)
            .Select(static (result, _) => result!)
            .Collect()
            .WithTrackingName(TrackingNames.Events);

        var combined = results.Combine(ModuleProviders.CollectModules(context)).Combine(ModuleProviders.GenerationEnabled(context))
            .Combine(ModuleProviders.RootNamespace(context))
            .WithTrackingName(TrackingNames.Combined);

        context.RegisterSourceOutput(combined, static (spc, source) => {
            var (((results, modules), enabled), rootNamespace) = source;
            if (!enabled) return;

            foreach (var diagnostic in results.Select(static result => result.Diagnostic).OfType<DiagnosticInfo>().Distinct())
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());
            // A partial record is found once per declaration with a base list.
            Emit(spc, modules, rootNamespace, [
                .. results.Select(static result => result.Event).OfType<EventInfo>()
                    .GroupBy(static info => info.TypeFqn, StringComparer.Ordinal).Select(static same => same.First())
            ]);
        });
    }

    private static EventResult? CreateResult(GeneratorSyntaxContext ctx) {
        var declaration = (TypeDeclarationSyntax)ctx.Node;
        // An abstract record is a base for events and is none itself.
        if (ctx.SemanticModel.GetDeclaredSymbol(declaration) is not INamedTypeSymbol { IsAbstract: false } type
            || !type.AllInterfaces.Any(static contract => NameOf(contract) == WebhookEventInterfaceMetadataName))
            return null;

        var location = LocationInfo.From(type);
        var typeName = type.ToDisplayString();
        foreach (var contract in type.AllInterfaces)
            if (OtherEvents.TryGetValue(NameOf(contract), out var other))
                return new EventResult(null, DiagnosticInfo.Create(IsAnotherEvent, location, typeName, other));

        string? name = null, description = null;
        var isDeclared = false;
        foreach (var attribute in type.GetAttributes()) {
            if (attribute.AttributeClass is not { } attributeClass || NameOf(attributeClass) != WebhookEventAttributeName) continue;

            isDeclared = true;
            name = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
            description = attribute.NamedArguments.FirstOrDefault(static named => named.Key == "Description").Value.Value as string;
        }

        var problem = isDeclared
            ? NameProblem(name) ?? TypeProblem(type)
            : "it has no name; put [WebhookEvent(\"invoice.paid\")] on it";
        if (problem is not null) return new EventResult(null, DiagnosticInfo.Create(Invalid, location, typeName, problem));

        var permissions = ImmutableArray.CreateBuilder<Permission>();
        var roles = ImmutableArray.CreateBuilder<string>();
        var claims = ImmutableArray.CreateBuilder<Claim>();
        var policies = ImmutableArray.CreateBuilder<string>();
        // The requirements of a base record hold for what derives from it, as the attributes say.
        for (var declared = type; declared is not null; declared = declared.BaseType)
            foreach (var attribute in declared.GetAttributes()) {
                if (attribute.AttributeClass is not { } attributeClass
                    || attributeClass.ContainingNamespace.ToDisplayString() != AuthorizationNamespace)
                    continue;

                switch (attributeClass.Name) {
                    case "RequirePermissionAttribute":
                        if (MemberPermissionDiscovery.ReadArguments(attribute, ctx.SemanticModel.Compilation) is not var (resource, verb, anyOf))
                            return new EventResult(null, DiagnosticInfo.Create(MemberPermissionDiscovery.ArgumentUnreadable, location, typeName,
                                "[RequirePermission]"));
                        permissions.Add(new Permission(resource, verb, anyOf));
                        break;
                    case "RequireRoleAttribute" when TextOf(attribute) is { } role:
                        roles.Add(role);
                        break;
                    case "RequirePolicyAttribute" when TextOf(attribute) is { } policy:
                        policies.Add(policy);
                        break;
                    case "RequireClaimAttribute" when TextOf(attribute) is { } claim:
                        claims.Add(new Claim(claim, attribute.ConstructorArguments.Length > 1 && !attribute.ConstructorArguments[1].IsNull
                            ? attribute.ConstructorArguments[1].Values.Select(static value => value.Value as string ?? "").ToImmutableArray()
                            : ImmutableArray<string>.Empty));
                        break;
                    case "RequireAuthenticatedAttribute":
                        break;
                    // A requirement nobody asks would look like one that holds.
                    case var other when other.StartsWith("Require", StringComparison.Ordinal) || other == "AllowAnonymousAttribute":
                        return new EventResult(null, DiagnosticInfo.Create(Invalid, location, typeName,
                            $"[{other.Substring(0, other.Length - "Attribute".Length)}] cannot be asked when somebody chooses an event for an endpoint; "
                            + "use [RequirePermission], [RequireRole], [RequireClaim] or [RequirePolicy]"));
                }
            }

        return new EventResult(new EventInfo(
            name!,
            description,
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            type.ContainingNamespace is { IsGlobalNamespace: false } containing ? containing.ToDisplayString() : string.Empty,
            permissions.ToImmutable(),
            roles.ToImmutable(),
            claims.ToImmutable(),
            policies.ToImmutable(),
            location), null);
    }

    private static string NameOf(INamedTypeSymbol type) {
        return type.ContainingNamespace is { IsGlobalNamespace: false } containing ? containing.ToDisplayString() + "." + type.MetadataName : type.MetadataName;
    }

    private static string? TextOf(AttributeData attribute) {
        return attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
    }

    private static string? NameProblem(string? name) {
        if (name == ReservedName) return $"'{ReservedName}' is the event of a test";

        return name is { Length: > 0 and <= MaxNameLength }
               && name.Split('.').All(static part => part.Length > 0 && part.All(static letter => letter is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_'))
            ? null
            : $"a name is up to {MaxNameLength} characters in parts of letters, digits and '_', separated by dots, like invoice.paid";
    }

    private static string? TypeProblem(INamedTypeSymbol type) {
        if (type.TypeKind != TypeKind.Class || type.TypeParameters.Length > 0) return "it is not on a record or class without type parameters";

        return DeviceKindGenerator.IsNameable(type)
            ? null
            : "its class is private, protected or file-local; make it public or internal, so the generated registration can name it";
    }

    private static void Emit(SourceProductionContext spc, IReadOnlyList<ModuleScanner.Module> modules, string rootNamespace,
        IReadOnlyList<EventInfo> events) {
        var byModule = new Dictionary<ModuleScanner.Module, List<EventInfo>>();
        foreach (var group in events.GroupBy(static info => info.Name, StringComparer.Ordinal)) {
            if (group.Count() > 1) {
                foreach (var info in group)
                    spc.ReportDiagnostic(DiagnosticInfo.Create(DuplicateName, info.Location, Plain(info.TypeFqn), info.Name).ToDiagnostic());
                continue;
            }

            var declared = group.First();
            if (ModuleScanner.FindBest(declared.Namespace, modules) is not { } module) {
                spc.ReportDiagnostic(DiagnosticInfo.Create(NotInModule, declared.Location, Plain(declared.TypeFqn)).ToDiagnostic());
                continue;
            }

            if (!byModule.TryGetValue(module, out var list)) byModule[module] = list = [];
            list.Add(declared);
        }

        foreach (var pair in byModule.OrderBy(static pair => pair.Key.Name, StringComparer.Ordinal)) {
            var module = pair.Key;
            var className = $"{module.Name}WebhookEventExtensions";
            var methodName = $"Add{module.Name}WebhookEvents";
            spc.AddSource($"{className}.g.cs", SourceText.From(
                Registration(module, className, methodName, rootNamespace, [.. pair.Value.OrderBy(static info => info.Name, StringComparer.Ordinal)]),
                Encoding.UTF8));

            var prefix = module.Namespace.Length > 0 ? $"global::{module.Namespace}." : "global::";
            ModuleDefaultsEmitter.EmitFiller(spc, module.Namespace, module.TypeName, ModuleDefaultsEmitter.AddWebhookEventsMethod, "WebhookEvents",
                $"{prefix}{className}.{methodName}(services);");
        }
    }

    private static string Plain(string fqn) {
        return fqn.Replace("global::", string.Empty);
    }

    private static string Registration(ModuleScanner.Module module, string className, string methodName, string rootNamespace,
        IReadOnlyList<EventInfo> events) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.WebhookEventRegistrationGenerator");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine();
        if (module.Namespace.Length > 0) {
            sb.AppendLine($"namespace {module.Namespace};");
            sb.AppendLine();
        }

        sb.AppendLine($"public static class {className}");
        sb.AppendLine("{");
        sb.AppendLine($"    public static {ModuleDefaultsEmitter.ServiceCollectionFqn} {methodName}(this {ModuleDefaultsEmitter.ServiceCollectionFqn} services)");
        sb.AppendLine("    {");
        foreach (var info in events) {
            sb.AppendLine("        services.AddSingleton(new global::Elarion.Abstractions.Webhooks.WebhookEventType");
            sb.AppendLine("        {");
            sb.AppendLine($"            Name = {SourceLiterals.String(info.Name)},");
            if (info.Description is not null) sb.AppendLine($"            Description = {SourceLiterals.String(info.Description)},");
            sb.AppendLine($"            Module = {SourceLiterals.String(module.Name)},");
            sb.AppendLine($"            Type = typeof({info.TypeFqn}),");
            sb.AppendLine($"            Requirements = new {Authorization}.AuthorizationRequirements(false, true,");
            sb.AppendLine($"                [{string.Join(", ", info.Permissions.Select(permission => PermissionOf(permission, rootNamespace)))}],");
            sb.AppendLine($"                [{string.Join(", ", info.Roles.Select(SourceLiterals.String))}],");
            sb.AppendLine($"                [{string.Join(", ", info.Claims.Select(ClaimOf))}],");
            sb.AppendLine($"                [{string.Join(", ", info.Policies.Select(SourceLiterals.String))}],");
            sb.AppendLine("                [])");
            sb.AppendLine("        });");
        }

        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string PermissionOf(Permission permission, string rootNamespace) {
        var main = $"new {Authorization}.PermissionRequirement({SourceLiterals.String(permission.Resource)} + "
                   + $"{Authorization}.RequirePermissionAttribute.Separator + {SourceLiterals.String(permission.Verb)})";
        return permission.AnyOf.Count == 0
            ? main
            : $"{main} {{ AnyOf = [{string.Join(", ", permission.AnyOf.Select(other => MemberPermissionDiscovery.ResolveCatalog(other, rootNamespace)))}] }}";
    }

    private static string ClaimOf(Claim claim) {
        return $"new {Authorization}.RequireClaimAttribute({string.Join(", ", new[] { claim.Type }.Concat(claim.Values).Select(SourceLiterals.String))})";
    }
}
