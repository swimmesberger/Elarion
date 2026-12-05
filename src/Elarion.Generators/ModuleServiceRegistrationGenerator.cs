using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators;

/// <summary>
/// Generates per-service and per-module DI registration extension methods for classes
/// annotated with <c>[Service]</c>, and fills in the host's <c>[GenerateKernelServiceRegistration]</c> method with
/// the kernel services: the <c>[Service]</c> classes whose namespace lies under no <c>[AppModule]</c>.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ModuleServiceRegistrationGenerator : IIncrementalGenerator {
    private const string TriggerAttributeMetadataName =
        "Elarion.Abstractions.GenerateModuleServicesAttribute";

    private const string KernelRegistrationAttributeMetadataName =
        "Elarion.Abstractions.GenerateKernelServiceRegistrationAttribute";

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

    private static readonly DiagnosticDescriptor KernelServiceIsNotRegistered = new(
        "ELSG021",
        "Kernel service is not registered",
        "Service '{0}' is in no module, and this assembly declares no [GenerateKernelServiceRegistration] method, " +
        "so nothing registers it",
        "Elarion.Generators",
        DiagnosticSeverity.Warning,
        true);

    private static readonly DiagnosticDescriptor InvalidKernelRegistrationMethod = new(
        "ELSG022",
        "Invalid kernel-service registration method",
        "Kernel-service registration method '{0}' must be declared 'static partial IServiceCollection {0}(this IServiceCollection services)' " +
        "on a non-generic static partial class, without a hand-written implementation",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor DuplicateKernelRegistrationMethod = new(
        "ELSG023",
        "Duplicate kernel-service registration method",
        "'{0}' is a second [GenerateKernelServiceRegistration] method in this assembly; only '{1}' registers the " +
        "kernel services",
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
        EquatableArray<string> ContractsForRegistration) {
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

    /// <summary>
    /// One host-authored <c>[GenerateKernelServiceRegistration]</c> method. <see cref="IsValid"/> is
    /// <see langword="false"/> when its shape is wrong (ELSG022); such a method gets no implementation.
    /// </summary>
    private sealed record KernelRegistrationDeclaration(
        bool IsValid,
        string Namespace,
        string ContainingTypeName,
        string DisplayName,
        string MethodAccessibility,
        string MethodName,
        string ParameterName,
        string HintName,
        LocationInfo Location);

    private static class TrackingNames {
        public const string Services = "Services";
        public const string KernelRegistrations = "KernelServiceRegistrations";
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
        var trigger = ModuleProviders.HasTrigger(context, TriggerAttributeMetadataName);

        var kernelRegistrations = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                KernelRegistrationAttributeMetadataName,
                static (node, _) => node is MethodDeclarationSyntax,
                static (ctx, _) => CreateKernelRegistration(ctx))
            .Where(static declaration => declaration is not null)
            .Select(static (declaration, _) => declaration!)
            .Collect()
            .WithTrackingName(TrackingNames.KernelRegistrations);

        var combined = services.Combine(modules).Combine(trigger).Combine(kernelRegistrations)
            .WithTrackingName(TrackingNames.Combined);

        context.RegisterSourceOutput(combined, static (spc, source) => {
            var (((results, modules), hasTrigger), declarations) = source;

            // A kernel-service method is an opt-in of its own: it works without the assembly trigger, and then
            // registers the kernel services only (the module aggregation stays the trigger's).
            if (!hasTrigger && declarations.IsEmpty) return;

            foreach (var result in results)
            foreach (var diagnostic in result.Diagnostics)
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());

            var serviceList = new List<ServiceInfo>();
            var kernelServices = new List<ServiceResult>();
            foreach (var result in results) {
                if (result.Service is null) continue;

                serviceList.Add(result.Service);
                if (FindModule(result.Service, modules) is null) kernelServices.Add(result);
            }

            var emitted = hasTrigger ? serviceList : kernelServices.Select(static r => r.Service!).ToList();
            foreach (var service in emitted.OrderBy(s => s.HintName, StringComparer.Ordinal)) {
                var code = GeneratePerServiceRegistration(service);
                spc.AddSource($"{service.HintName}.g.cs", SourceText.From(code, Encoding.UTF8));
            }

            if (hasTrigger) GenerateModuleAggregations(spc, serviceList, modules);

            GenerateKernelRegistration(spc, declarations, kernelServices);
        });
    }

    private static KernelRegistrationDeclaration? CreateKernelRegistration(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not IMethodSymbol method) return null;

        var containingType = method.ContainingType;
        var fmt = SymbolDisplayFormat.FullyQualifiedFormat;
        return new KernelRegistrationDeclaration(
            RegistrationMethodShape.IsValid(method),
            GetNamespace(containingType),
            containingType.Name,
            $"{containingType.ToDisplayString()}.{method.Name}",
            RegistrationMethodShape.AccessibilityKeyword(method.DeclaredAccessibility),
            method.Name,
            method.Parameters.Length > 0 ? method.Parameters[0].Name : "services",
            $"{HintNames.Sanitize(containingType.ToDisplayString(fmt))}_{method.Name}.KernelServices",
            LocationInfo.From((ctx.TargetNode as MethodDeclarationSyntax)?.Identifier.GetLocation()));
    }

    private static void GenerateKernelRegistration(
        SourceProductionContext spc,
        ImmutableArray<KernelRegistrationDeclaration> declarations,
        IReadOnlyList<ServiceResult> kernelServices) {
        // Provider order is unspecified: the first declaration by file position is the one that registers.
        var ordered = declarations
            .OrderBy(static d => d.Location.FilePath, StringComparer.Ordinal)
            .ThenBy(static d => d.Location.TextSpan.Start)
            .ToList();

        KernelRegistrationDeclaration? winner = null;
        foreach (var declaration in ordered) {
            if (!declaration.IsValid) {
                spc.ReportDiagnostic(DiagnosticInfo
                    .Create(InvalidKernelRegistrationMethod, declaration.Location, declaration.MethodName)
                    .ToDiagnostic());
                continue;
            }

            if (winner is not null) {
                // Implemented empty, so the author sees this error and not a cascading CS8795.
                spc.ReportDiagnostic(DiagnosticInfo
                    .Create(
                        DuplicateKernelRegistrationMethod,
                        declaration.Location,
                        declaration.DisplayName,
                        winner.DisplayName)
                    .ToDiagnostic());
                AddKernelRegistrationSource(spc, declaration, []);
                continue;
            }

            winner = declaration;
        }

        var services = kernelServices
            .Select(static r => r.Service!)
            .OrderBy(static s => s.ImplementationFqn, StringComparer.Ordinal)
            .ToList();

        if (winner is not null) {
            AddKernelRegistrationSource(spc, winner, services);
            return;
        }

        // An invalid declaration already reports ELSG022; warning on every service besides would only repeat it.
        if (ordered.Count > 0) return;

        foreach (var result in kernelServices.OrderBy(static r => r.Service!.ImplementationFqn, StringComparer.Ordinal))
            spc.ReportDiagnostic(DiagnosticInfo
                .Create(KernelServiceIsNotRegistered, result.Location, result.Service!.ImplementationFqn)
                .ToDiagnostic());
    }

    private static void AddKernelRegistrationSource(
        SourceProductionContext spc,
        KernelRegistrationDeclaration declaration,
        IReadOnlyList<ServiceInfo> services) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Source: Elarion.Generators.ModuleServiceRegistrationGenerator (kernel services)");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591 // Generated code is not documented; a consuming project that enables GenerateDocumentationFile must not be warned about it.");
        sb.AppendLine();
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine();
        AppendNamespaceDeclaration(sb, declaration.Namespace);
        sb.AppendLine($"partial class {declaration.ContainingTypeName}");
        sb.AppendLine("{");
        sb.AppendLine(
            $"    {declaration.MethodAccessibility} static partial IServiceCollection {declaration.MethodName}(this IServiceCollection {declaration.ParameterName})");
        sb.AppendLine("    {");
        foreach (var service in services)
            sb.AppendLine(
                $"        {GetRegistrationTypeReference(service)}.{service.RegistrationMethodName}({declaration.ParameterName});");

        sb.AppendLine($"        return {declaration.ParameterName};");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        spc.AddSource($"{declaration.HintName}.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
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
            contractsForRegistration);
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

    private static string GeneratePerServiceRegistration(ServiceInfo service) {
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
        sb.AppendLine($"            typeof({service.AnchorFqn}),");
        sb.AppendLine($"            typeof({service.ImplementationFqn}),");
        sb.AppendLine($"            {lifetime}));");

        foreach (var contract in service.ContractsForRegistration) {
            if (string.Equals(contract, service.AnchorFqn, StringComparison.Ordinal)) continue;

            sb.AppendLine("        services.Add(new ServiceDescriptor(");
            sb.AppendLine($"            typeof({contract}),");
            sb.AppendLine($"            sp => sp.GetRequiredService<{service.AnchorFqn}>(),");
            sb.AppendLine($"            {lifetime}));");
        }

        if (service.IsHostedService) {
            sb.AppendLine("        services.Add(new ServiceDescriptor(");
            sb.AppendLine("            typeof(global::Microsoft.Extensions.Hosting.IHostedService),");
            sb.AppendLine(
                $"            sp => (global::Microsoft.Extensions.Hosting.IHostedService)sp.GetRequiredService<{service.AnchorFqn}>(),");
            sb.AppendLine("            ServiceLifetime.Singleton));");
        }

        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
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
