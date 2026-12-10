using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Generates per-service and per-module DI registration extension methods for classes
/// annotated with <c>[Service]</c>, and the assembly's <c>ElarionAssemblyServices</c>, which registers the kernel
/// services: the <c>[Service]</c> classes whose namespace lies under no <c>[AppModule]</c>. The composition entry of
/// every host that references the assembly calls it, never gated (ADR-0152, which replaces ADR-0135's host-declared
/// method).
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ModuleServiceRegistrationGenerator : IIncrementalGenerator {

    private const string ServiceAttributeMetadataName =
        "Elarion.Abstractions.ServiceAttribute";

    private const string ServiceScopeMetadataName =
        "Elarion.Abstractions.ServiceScope";

    private const string FeatureVariantAttributeMetadataName =
        "Elarion.Abstractions.Features.FeatureVariantAttribute";

    private const string ConfigurationVariantAttributeMetadataName =
        "Elarion.Abstractions.Features.ConfigurationVariantAttribute";

    private const string HostedServiceMetadataName =
        "Microsoft.Extensions.Hosting.IHostedService";

    private const string BackgroundServiceMetadataName =
        "Microsoft.Extensions.Hosting.BackgroundService";

    private static readonly DiagnosticDescriptor HostedServiceScopeMustBeSingleton = new(
        "ELSG001",
        "Hosted service scope must be singleton",
        "Hosted service '{0}' must use ServiceScope.Singleton. Current scope is '{1}'.",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor InvalidExplicitServiceContract = new(
        "ELSG002",
        "Invalid explicit service contract",
        "Service contract '{0}' is not assignable from implementation '{1}'",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor GenericServicesAreNotSupported = new(
        "ELSG003",
        "Generic services are not supported",
        "Generic service implementation '{0}' is not supported",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private sealed record ServiceInfo(
        string ServiceIdentifier,
        string Namespace,
        string ImplementationFqn,
        string AnchorFqn,
        string HintName,
        ServiceScope Scope,
        bool IsHostedService,
        EquatableArray<string> ContractsForRegistration,
        ModuleContractForwarders.Discovery ContractCalls) {
        public string RegistrationTypeName => $"{ServiceIdentifier}ServiceRegistration";

        public string RegistrationMethodName => $"Add{ServiceIdentifier}Service";
    }

    private enum ServiceScope {
        Scoped = 0,
        Singleton = 1,
        Transient = 2
    }

    /// <summary>A discovered service: either a registration model or the diagnostics that rejected it.</summary>
    private sealed record ServiceResult(
        ServiceInfo? Service,
        EquatableArray<DiagnosticInfo> Diagnostics,
        LocationInfo Location);

    private static class TrackingNames {
        public const string Services = "Services";
        public const string Combined = "ServicesCombined";
    }

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var services = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ServiceAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => CreateServiceResult(ctx))
            .Where(static result => result is not null)
            .Select(static (result, _) => result!)
            .Collect()
            .WithTrackingName(TrackingNames.Services);

        var modules = ModuleProviders.CollectModules(context);
        var enabled = ModuleProviders.GenerationEnabled(context);
        var rootNamespace = ModuleProviders.RootNamespace(context);

        var combined = services.Combine(modules).Combine(enabled).Combine(rootNamespace)
            .WithTrackingName(TrackingNames.Combined);

        context.RegisterSourceOutput(combined, static (spc, source) => {
            var (((results, modules), enabled), rootNs) = source;
            if (!enabled) return;

            foreach (var result in results)
            foreach (var diagnostic in result.Diagnostics)
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());

            var serviceList = new List<ServiceInfo>();
            var kernelServices = new List<ServiceInfo>();
            foreach (var result in results) {
                if (result.Service is null) continue;

                serviceList.Add(result.Service);
                if (FindModule(result.Service, modules) is null) {
                    kernelServices.Add(result.Service);
                    continue;
                }

                // Only a module's service switches module code on a contract call: a kernel service runs as its caller.
                foreach (var diagnostic in result.Service.ContractCalls.Diagnostics)
                    spc.ReportDiagnostic(diagnostic.ToDiagnostic());
            }

            foreach (var service in serviceList.OrderBy(s => s.HintName, StringComparer.Ordinal)) {
                // A kernel service runs as its caller; a module's hosted service and contract calls as its module.
                var code = GeneratePerServiceRegistration(service, FindModule(service, modules) is not null);
                spc.AddSource($"{service.HintName}.g.cs", SourceText.From(code, Encoding.UTF8));
            }

            GenerateModuleAggregations(spc, serviceList, modules);
            spc.AddSource(
                $"{AssemblyServices.TypeName}.g.cs",
                SourceText.From(AssemblyServices.Build(rootNs, kernelServices
                    .OrderBy(static s => s.ImplementationFqn, StringComparer.Ordinal)
                    .Select(static s => $"{GetRegistrationTypeReference(s)}.{s.RegistrationMethodName}(services);")),
                    Encoding.UTF8));
        });
    }

    private static ServiceResult? CreateServiceResult(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol classSymbol || classSymbol.IsAbstract ||
            ctx.Attributes.Length == 0) return null;

        var compilation = ctx.SemanticModel.Compilation;

        // A [FeatureVariant]/[ConfigurationVariant] modifies how its [Service] is registered (keyed + transparent
        // contract registration, emitted by VariantServiceRegistrationGenerator). Skip the plain registration here
        // so the two never double-register the same contract.
        if (HasVariantAttribute(classSymbol, compilation)) return null;

        var serviceScopeSymbol = compilation.GetTypeByMetadataName(ServiceScopeMetadataName);
        if (serviceScopeSymbol is null) return null;

        var hostedServiceSymbol = compilation.GetTypeByMetadataName(HostedServiceMetadataName);
        var backgroundServiceSymbol = compilation.GetTypeByMetadataName(BackgroundServiceMetadataName);

        var fmt = SymbolDisplayFormat.FullyQualifiedFormat;
        var serviceAttr = ctx.Attributes[0];
        var location = (ctx.TargetNode as ClassDeclarationSyntax)?.Identifier.GetLocation();
        var locationInfo = LocationInfo.From(location);
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();

        if (IsGenericOrNestedInGenericType(classSymbol)) {
            diagnostics.Add(DiagnosticInfo.Create(
                GenericServicesAreNotSupported,
                location,
                classSymbol.ToDisplayString(fmt)));
            return new ServiceResult(null, diagnostics.ToImmutable(), locationInfo);
        }

        var scope = ParseScope(serviceAttr, serviceScopeSymbol);
        var explicitContracts = ServiceContractResolver.GetExplicitContracts(serviceAttr);
        var hasInvalidExplicitContracts = false;
        foreach (var explicitContract in explicitContracts) {
            if (IsAssignableTo(classSymbol, explicitContract)) continue;

            diagnostics.Add(DiagnosticInfo.Create(
                InvalidExplicitServiceContract,
                location,
                explicitContract.ToDisplayString(fmt),
                classSymbol.ToDisplayString(fmt)));
            hasInvalidExplicitContracts = true;
        }

        if (hasInvalidExplicitContracts) return new ServiceResult(null, diagnostics.ToImmutable(), locationInfo);

        var resolvedContracts = ServiceContractResolver.ResolveContractFqns(classSymbol, serviceAttr, fmt);
        var isHostedService = IsHostedService(classSymbol, hostedServiceSymbol, backgroundServiceSymbol);
        if (isHostedService && scope != ServiceScope.Singleton) {
            diagnostics.Add(DiagnosticInfo.Create(
                HostedServiceScopeMustBeSingleton,
                location,
                classSymbol.ToDisplayString(fmt),
                scope.ToString()));
            return new ServiceResult(null, diagnostics.ToImmutable(), locationInfo);
        }

        var contractsForRegistration = RemoveHostedServiceContract(resolvedContracts);
        if (contractsForRegistration.IsEmpty)
            contractsForRegistration = ImmutableArray.Create(classSymbol.ToDisplayString(fmt));

        // AsSelf: the implementation type becomes the anchor, the one registration that creates the instance; every
        // contract forwards to it, so the class and its interfaces resolve to one instance per lifetime.
        if (ServiceContractResolver.ReadAsSelf(serviceAttr))
            contractsForRegistration = ServiceContractResolver.DistinctPreservingOrder(
                new[] { classSymbol.ToDisplayString(fmt) }.Concat(contractsForRegistration));

        var anchor = contractsForRegistration[0];
        var implementationFqn = classSymbol.ToDisplayString(fmt);
        var contractCalls = ModuleContractForwarders.Discover(classSymbol, contractsForRegistration, explicitContracts,
            location);
        var serviceIdentifier = GetServiceIdentifier(classSymbol);
        var ns = GetNamespace(classSymbol);
        var hintName = HintNames.Sanitize(classSymbol.ToDisplayString(fmt));

        var service = new ServiceInfo(
            serviceIdentifier,
            ns,
            implementationFqn,
            anchor,
            hintName,
            scope,
            isHostedService,
            contractsForRegistration,
            contractCalls);
        return new ServiceResult(service, ImmutableArray<DiagnosticInfo>.Empty, locationInfo);
    }

    private static bool HasVariantAttribute(INamedTypeSymbol classSymbol, Compilation compilation) {
        var featureVariantSymbol = compilation.GetTypeByMetadataName(FeatureVariantAttributeMetadataName);
        var configurationVariantSymbol = compilation.GetTypeByMetadataName(ConfigurationVariantAttributeMetadataName);
        if (featureVariantSymbol is null && configurationVariantSymbol is null) return false;

        foreach (var attribute in classSymbol.GetAttributes()) {
            if (attribute.AttributeClass is not { } attributeClass) continue;

            if (SymbolEqualityComparer.Default.Equals(attributeClass.OriginalDefinition, featureVariantSymbol) ||
                SymbolEqualityComparer.Default.Equals(attributeClass.OriginalDefinition, configurationVariantSymbol))
                return true;
        }

        return false;
    }

    private static ServiceScope ParseScope(AttributeData serviceAttr, INamedTypeSymbol serviceScopeSymbol) {
        foreach (var namedArgument in serviceAttr.NamedArguments) {
            if (!string.Equals(namedArgument.Key, "Scope", StringComparison.Ordinal)) continue;

            if (namedArgument.Value.Value is int intValue &&
                Enum.IsDefined(typeof(ServiceScope), intValue))
                return (ServiceScope)intValue;

            if (namedArgument.Value.Type is INamedTypeSymbol enumType &&
                SymbolEqualityComparer.Default.Equals(enumType, serviceScopeSymbol) &&
                namedArgument.Value.Value is not null &&
                int.TryParse(namedArgument.Value.Value.ToString(), out var parsedInt) &&
                Enum.IsDefined(typeof(ServiceScope), parsedInt))
                return (ServiceScope)parsedInt;
        }

        return ServiceScope.Scoped;
    }

    private static ImmutableArray<string> RemoveHostedServiceContract(ImmutableArray<string> contracts) {
        var filtered = contracts
            .Where(contract =>
                !string.Equals(contract, "global::" + HostedServiceMetadataName, StringComparison.Ordinal))
            .ToImmutableArray();
        return filtered;
    }

    private static bool IsHostedService(
        INamedTypeSymbol classSymbol,
        INamedTypeSymbol? hostedServiceSymbol,
        INamedTypeSymbol? backgroundServiceSymbol) {
        var implementsHosted = hostedServiceSymbol is not null &&
                               classSymbol.AllInterfaces.Any(i =>
                                   SymbolEqualityComparer.Default.Equals(i, hostedServiceSymbol));
        var derivesBackground =
            backgroundServiceSymbol is not null && InheritsFrom(classSymbol, backgroundServiceSymbol);
        return implementsHosted || derivesBackground;
    }

    private static bool InheritsFrom(INamedTypeSymbol type, ITypeSymbol baseType) {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
                return true;

        return false;
    }

    private static bool IsAssignableTo(INamedTypeSymbol source, ITypeSymbol destination) {
        if (SymbolEqualityComparer.Default.Equals(source, destination)) return true;

        if (destination.TypeKind == TypeKind.Interface &&
            source.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, destination)))
            return true;

        return InheritsFrom(source, destination);
    }

    private static bool IsGenericOrNestedInGenericType(INamedTypeSymbol classSymbol) {
        for (var current = classSymbol; current is not null; current = current.ContainingType)
            if (current.TypeParameters.Length > 0)
                return true;

        return false;
    }

    private static string GetServiceIdentifier(INamedTypeSymbol classSymbol) {
        var names = new Stack<string>();
        for (var current = classSymbol; current is not null; current = current.ContainingType) names.Push(current.Name);

        return string.Join("_", names);
    }

    private static string GetNamespace(INamedTypeSymbol typeSymbol) {
        var ns = typeSymbol.ContainingNamespace;
        if (ns is null || ns.IsGlobalNamespace) return string.Empty;

        return ns.ToDisplayString();
    }

    private static void GenerateModuleAggregations(
        SourceProductionContext spc,
        IReadOnlyList<ServiceInfo> services,
        IReadOnlyList<ModuleScanner.Module> modules) {
        var moduleServices = modules.ToDictionary(module => module, _ => new List<ServiceInfo>());
        foreach (var service in services)
            if (FindModule(service, modules) is { } module)
                moduleServices[module].Add(service);

        foreach (var kvp in moduleServices.OrderBy(k => k.Key.Name, StringComparer.Ordinal)) {
            var module = kvp.Key;
            var moduleName = module.Name;
            var serviceList = kvp.Value;
            if (serviceList.Count == 0) continue;

            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated/>");
            sb.AppendLine("// Source: Elarion.Generators.ModuleServiceRegistrationGenerator (module aggregation)");
            sb.AppendLine("#nullable enable");
            sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
            sb.AppendLine();
            sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
            sb.AppendLine();
            AppendNamespaceDeclaration(sb, module.Namespace);
            sb.AppendLine($"public static class {moduleName}ServiceExtensions");
            sb.AppendLine("{");
            sb.AppendLine(
                $"    public static IServiceCollection Add{moduleName}Services(this IServiceCollection services)");
            sb.AppendLine("    {");
            foreach (var service in serviceList.OrderBy(s => s.ServiceIdentifier, StringComparer.Ordinal))
                sb.AppendLine(
                    $"        {GetRegistrationTypeReference(service)}.{service.RegistrationMethodName}(services);");

            sb.AppendLine("        return services;");
            sb.AppendLine("    }");
            sb.AppendLine("}");

            spc.AddSource($"{moduleName}ServiceExtensions.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));

            var nsPrefix = module.Namespace.Length > 0 ? $"global::{module.Namespace}." : "global::";
            ModuleDefaultsEmitter.EmitFiller(
                spc,
                module.Namespace,
                module.TypeName,
                ModuleDefaultsEmitter.AddServicesMethod,
                "Services",
                $"{nsPrefix}{moduleName}ServiceExtensions.Add{moduleName}Services(services);");
        }
    }

    private static string GeneratePerServiceRegistration(ServiceInfo service, bool inModule) {
        // A module's service registered under a module contract: the class becomes the anchor, so the contract can put
        // its generated forwarder in front of the one instance while the host tracks module code (ADR-0172).
        var forwarders = inModule ? service.ContractCalls.Forwarders : EquatableArray<ModuleContractForwarders.Forwarder>.Empty;
        var anchor = forwarders.IsEmpty ? service.AnchorFqn : service.ImplementationFqn;
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.ModuleServiceRegistrationGenerator");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine();
        AppendNamespaceDeclaration(sb, service.Namespace);
        sb.AppendLine($"public static class {service.RegistrationTypeName}");
        sb.AppendLine("{");
        sb.AppendLine(
            $"    public static IServiceCollection {service.RegistrationMethodName}(this IServiceCollection services)");
        sb.AppendLine("    {");

        var lifetime = service.Scope switch {
            ServiceScope.Singleton => "ServiceLifetime.Singleton",
            ServiceScope.Transient => "ServiceLifetime.Transient",
            _ => "ServiceLifetime.Scoped"
        };

        sb.AppendLine($"        services.Add(new ServiceDescriptor(");
        sb.AppendLine($"            typeof({anchor}),");
        sb.AppendLine($"            typeof({service.ImplementationFqn}),");
        sb.AppendLine($"            {lifetime}));");

        foreach (var contract in service.ContractsForRegistration) {
            if (string.Equals(contract, anchor, StringComparison.Ordinal)) continue;

            if (forwarders.FirstOrDefault(f => string.Equals(f.ContractFqn, contract, StringComparison.Ordinal)) is
                { } forwarder) {
                ModuleContractForwarders.AppendRegistration(sb, forwarder, service.ImplementationFqn, lifetime);
                continue;
            }

            sb.AppendLine("        services.Add(new ServiceDescriptor(");
            sb.AppendLine($"            typeof({contract}),");
            sb.AppendLine($"            sp => sp.GetRequiredService<{anchor}>(),");
            sb.AppendLine($"            {lifetime}));");
        }

        if (service.IsHostedService) {
            sb.AppendLine("        services.Add(new ServiceDescriptor(");
            sb.AppendLine("            typeof(global::Microsoft.Extensions.Hosting.IHostedService),");
            // A module's hosted service runs as its module's code while the host tracks it (ADR-0181), so its loop, and
            // what it starts, takes on the module's database role.
            var hosted = $"(global::Microsoft.Extensions.Hosting.IHostedService)sp.GetRequiredService<{anchor}>()";
            sb.AppendLine(inModule
                ? $"            sp => global::Elarion.Modules.ModuleHostedService.For(sp, typeof({service.ImplementationFqn}), {hosted}),"
                : $"            sp => {hosted},");
            sb.AppendLine("            ServiceLifetime.Singleton));");
        }

        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
        foreach (var forwarder in forwarders)
            ModuleContractForwarders.AppendClass(sb, forwarder);

        sb.AppendLine("}");
        return sb.ToString();
    }

    // Delegate to the canonical matcher so module aggregation and kernel registration share one placement rule and
    // cannot drift from it: a service belongs to the module whose namespace is the longest prefix of its own.
    private static ModuleScanner.Module? FindModule(ServiceInfo service, IReadOnlyList<ModuleScanner.Module> modules) {
        return ModuleScanner.FindBest(service.Namespace, modules);
    }

    private static string GetRegistrationTypeReference(ServiceInfo service) {
        if (service.Namespace.Length == 0) return service.RegistrationTypeName;

        return $"global::{service.Namespace}.{service.RegistrationTypeName}";
    }

    private static void AppendNamespaceDeclaration(StringBuilder sb, string ns) {
        if (ns.Length == 0) return;

        sb.AppendLine($"namespace {ns};");
        sb.AppendLine();
    }
}
